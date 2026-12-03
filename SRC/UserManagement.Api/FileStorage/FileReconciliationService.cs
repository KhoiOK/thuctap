using UserManagement.Api.Data.Mongo.Repositories;

namespace UserManagement.Api.FileStorage;

/// <summary>One asset that lives on the CDN but is not referenced by any live record.</summary>
/// <param name="PublicId">The public id of the orphaned asset.</param>
/// <param name="Kind">Where the asset was found.</param>
/// <param name="Bytes">The size of the asset, when it is known.</param>
/// <param name="Detail">A technical description - never personal data.</param>
public sealed record OrphanedAsset(string PublicId, string Kind, long Bytes, string Detail);

/// <summary>The result of one reconciliation run.</summary>
/// <param name="CheckedAtUtc">When the report was produced.</param>
/// <param name="ReferencedCount">How many assets are referenced by a live record.</param>
/// <param name="Orphans">The assets that are on the CDN but not referenced any more.</param>
/// <param name="PendingDeletions">How many deletions are still queued.</param>
/// <param name="AbandonedDeletions">How many deletions were abandoned after too many attempts.</param>
public sealed record FileReconciliationReport(
    DateTime CheckedAtUtc,
    int ReferencedCount,
    IReadOnlyList<OrphanedAsset> Orphans,
    long PendingDeletions,
    long AbandonedDeletions);

/// <summary>
/// Reconciles the assets that live on the CDN with the records that reference them
/// (Phase 6).
///
/// <para>
/// <b>Why.</b> The delete paths of the application remove the database row first and
/// the asset second. That is the right order - the database is the source of truth -
/// but it means an asset whose delete failed becomes invisible: no row points at it,
/// so neither the application nor an operator can find it. Audit finding
/// <b>P1-08</b> asked for exactly this: "a reconciliation report lists orphans".
/// </para>
///
/// <para>
/// The reconciliation answers the question "which images are on the CDN but not
/// referenced by any record any more?" and it can do it from two directions:
///
/// <list type="bullet">
/// <item><b>From the CDN.</b> List the assets of the configured folder and check each
/// one against the public ids that the live records hold. Whatever is left is an
/// orphan.</item>
/// <item><b>From the queue.</b> List the deletions that are still pending or that were
/// abandoned. They are orphans by definition - the record is gone and the asset is
/// still there.</item>
/// </list>
///
/// <para>
/// The report is a DIAGNOSTIC. It never deletes anything: a report that deletes would
/// be able to remove an asset that a live record points at (for example because the
/// listing was truncated), and that would be a data-loss bug. The actual removals are
/// the business of the delete paths and of the retry job.
/// </para>
/// </summary>
public sealed class FileReconciliationService
{
    private readonly ICloudinaryStorage _cloudinary;
    private readonly IIdentityDocumentRepository _documents;
    private readonly IPendingFileDeletionRepository _pending;
    private readonly TimeProvider _time;
    private readonly ILogger<FileReconciliationService> _logger;

    public FileReconciliationService(
        ICloudinaryStorage cloudinary,
        IIdentityDocumentRepository documents,
        IPendingFileDeletionRepository pending,
        TimeProvider time,
        ILogger<FileReconciliationService> logger)
    {
        _cloudinary = cloudinary;
        _documents = documents;
        _pending = pending;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Produces the reconciliation report.
    /// </summary>
    /// <param name="folder">
    /// The folder to reconcile, relative to the configured root folder. An empty
    /// value reconciles the whole root folder.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<FileReconciliationReport> ReconcileAsync(
        string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // ---- 1. the public ids that the live records hold ----
        var referenced = await CollectReferencedPublicIdsAsync(cancellationToken);

        // ---- 2. the assets that live on the CDN ----
        var assets = await _cloudinary.ListAssetsAsync(folder ?? string.Empty, 500, cancellationToken);

        var orphans = new List<OrphanedAsset>();

        foreach (var asset in assets)
        {
            if (referenced.Contains(asset.PublicId))
            {
                continue;
            }

            orphans.Add(new OrphanedAsset(
                asset.PublicId,
                "Cdn",
                asset.Bytes,
                "The asset is on the CDN but no live record references it."));
        }

        // ---- 3. the deletions that are still queued ----
        // The ABANDONED records are included too: they are permanent orphans, and the
        // report is the only place where they are still visible.
        var pendingRecords = await _pending.ListAllAsync(500, cancellationToken);

        foreach (var record in pendingRecords)
        {
            orphans.Add(new OrphanedAsset(
                record.PublicId,
                record.AbandonedAt is null ? "PendingDeletion" : "AbandonedDeletion",
                0,
                record.AbandonedAt is null
                    ? $"The deletion is queued ({record.AttemptCount} attempt(s) so far, reason: {record.Reason})."
                    : $"The deletion was abandoned after {record.AttemptCount} attempt(s) (reason: {record.Reason})."));
        }

        var pendingCount = await _pending.CountPendingAsync(cancellationToken);
        var abandonedCount = await _pending.CountAbandonedAsync(cancellationToken);

        var report = new FileReconciliationReport(
            now,
            referenced.Count,
            orphans,
            pendingCount,
            abandonedCount);

        if (orphans.Count > 0)
        {
            _logger.LogWarning(
                "The reconciliation found {Count} orphaned asset(s) ({Pending} pending deletion(s), {Abandoned} abandoned).",
                orphans.Count, pendingCount, abandonedCount);
        }
        else
        {
            _logger.LogInformation(
                "The reconciliation found no orphaned asset ({Referenced} referenced asset(s)).",
                referenced.Count);
        }

        return report;
    }

    /// <summary>
    /// Collects the public ids that the live identity documents reference.
    /// </summary>
    /// <remarks>
    /// Only the documents of the users that are NOT soft-deleted are taken into
    /// account, because the assets of a soft-deleted user are supposed to be gone.
    /// A document that is still referenced by a live record is NEVER reported as an
    /// orphan - that is the rule that makes the report safe.
    /// </remarks>
    private async Task<HashSet<string>> CollectReferencedPublicIdsAsync(CancellationToken cancellationToken)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);

        // The repository lists the documents of ONE user, so the users are walked one
        // by one. The list is bounded by the page size of the report.
        var page = 1;
        const int pageSize = 100;

        while (true)
        {
            var result = await _documents.ListLiveForReconciliationAsync(page, pageSize, cancellationToken);

            if (result.Count == 0)
            {
                break;
            }

            foreach (var document in result)
            {
                if (!string.IsNullOrWhiteSpace(document.FrontImagePublicId))
                {
                    referenced.Add(document.FrontImagePublicId);
                }
                if (!string.IsNullOrWhiteSpace(document.BackImagePublicId))
                {
                    referenced.Add(document.BackImagePublicId);
                }
            }

            if (result.Count < pageSize)
            {
                break;
            }

            page++;
        }

        return referenced;
    }
}
