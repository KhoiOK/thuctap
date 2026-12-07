using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Data.Retention;
using UserManagement.Api.Entities;
using UserManagement.Api.FileStorage;

namespace UserManagement.Api.Data.Retention;

/// <summary>
/// The result of one purge run.
/// </summary>
public sealed class RetentionPurgeResult
{
    /// <summary>When the purge ran.</summary>
    public DateTime RanAtUtc { get; init; }

    /// <summary>Whether the purge actually deleted anything.</summary>
    public bool DryRun { get; init; }

    /// <summary>The cut-off instant: the documents created before it are the candidates.</summary>
    public DateTime CutOffUtc { get; init; }

    /// <summary>How many documents were examined.</summary>
    public int Examined { get; init; }

    /// <summary>How many documents had their images deleted.</summary>
    public int ImagesDeleted { get; init; }

    /// <summary>
    /// How many documents could not be purged because their asset deletion failed.
    /// They stay in the queue of Phase 6 and are retried; they are NOT counted as
    /// purged, because the image is still on the CDN.
    /// </summary>
    public int Failed { get; init; }

    /// <summary>How many audit entries were written.</summary>
    public int AuditEntriesWritten { get; init; }

    /// <summary>
    /// How many audit entries were removed because they outlived the retention
    /// period of the trail.
    /// </summary>
    public int AuditEntriesPurged { get; init; }

    /// <summary>
    /// How many audit entries WOULD be removed by the dry run.
    /// </summary>
    public int AuditEntriesPendingPurge { get; init; }

    /// <summary>
    /// The public ids of the assets whose deletion failed. They are technical
    /// identifiers - never a name, a document number or any other personal data.
    /// </summary>
    public IReadOnlyList<string> FailedPublicIds { get; init; } = Array.Empty<string>();
}

/// <summary>
/// The retention policy of the personal data (F-07).
///
/// <para>
/// <b>The obligation.</b> The system stores the images of the national ID cards of
/// real people. Such data must be kept only as long as the purpose requires, and
/// then erased. This service is the mechanism that makes that true instead of
/// merely intended.
/// </para>
///
/// <para>
/// <b>The split: the image is deleted, the metadata is kept.</b> The organisation
/// needs the <i>record</i> of a document - its type, its number, its dates - long
/// after it needs the <i>image</i> of it. Deleting both would destroy the business
/// data; keeping both for ever would violate the law. So the purge deletes the
/// Cloudinary asset and then clears the image references of the document, while the
/// type, the number and the dates stay exactly where they are.
/// </para>
///
/// <para>
/// <b>The deletion is durable.</b> It goes through
/// <see cref="IFileDeletionService"/>, which writes the obligation to the
/// <c>pendingFileDeletions</c> collection BEFORE the attempt (Phase 6). A Cloudinary
/// outage therefore cannot leave a copy of a card on the CDN for ever: the failure
/// is queued and retried by <see cref="FileDeletionRetryService"/>.
/// </para>
///
/// <para>
/// <b>The order matters.</b> The asset is deleted FIRST and the references are
/// cleared only when the deletion SUCCEEDED. If the order were the other way
/// around, a failed delete would leave an image on the CDN that no record points
/// at any more - the exact orphan that Phase 6 exists to eliminate.
/// </para>
/// </summary>
public class RetentionService
{
    /// <summary>The reason recorded for the assets erased by the retention policy.</summary>
    public const string ReasonRetentionPurge = "RetentionPurge";

    /// <summary>The audit action recorded for a purged document.</summary>
    public const string AuditActionPurge = "RetentionPurge";

    private readonly IIdentityDocumentRepository _documents;
    private readonly IFileDeletionService _deletions;
    private readonly IAuditLogRepository _auditLog;
    private readonly DataRetentionOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RetentionService> _logger;

    public RetentionService(
        IIdentityDocumentRepository documents,
        IFileDeletionService deletions,
        IAuditLogRepository auditLog,
        IOptions<DataRetentionOptions> options,
        TimeProvider time,
        ILogger<RetentionService> logger)
    {
        _documents = documents;
        _deletions = deletions;
        _auditLog = auditLog;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Runs one purge.
    ///
    /// <param name="dryRun">
    /// When <c>true</c>, nothing is deleted and nothing is cleared: the run only
    /// REPORTS what it would do. This is what the administrator sees before
    /// enabling the purge - a purge that cannot be previewed is a purge that
    /// nobody will enable.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// </summary>
    public async Task<RetentionPurgeResult> PurgeAsync(
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // The two policies are INDEPENDENT. A deployment may have no obligation to
        // erase the images (the images are kept for ever) and still want the audit
        // trail pruned - or the other way round. So neither of them may short-circuit
        // the other.
        var retention = _options.ImageRetention;
        var imagePurgeEnabled = retention > TimeSpan.Zero;

        if (!imagePurgeEnabled)
        {
            _logger.LogInformation(
                "The image retention period is not positive: the images are kept for ever.");
        }

        var cutOff = imagePurgeEnabled ? now - retention : now;

        // The audit trail has its OWN retention period: the trail is the evidence of
        // what the system did, and it is kept for years - but not for ever.
        var auditRetention = _options.AuditLogRetention;
        var auditCutOff = auditRetention > TimeSpan.Zero ? now - auditRetention : (DateTime?)null;

        var candidates = imagePurgeEnabled
            ? await _documents.ListImagesPastRetentionAsync(
                cutOff,
                _options.BatchSize,
                cancellationToken)
            : Array.Empty<IdentityDocument>();

        var auditPending = auditCutOff is { } cut
            ? await _auditLog.CountOlderThanAsync(cut, cancellationToken)
            : 0;

        if (candidates.Count == 0 && auditPending == 0)
        {
            return new RetentionPurgeResult
            {
                RanAtUtc = now,
                DryRun = dryRun,
                CutOffUtc = cutOff,
                Examined = 0
            };
        }

        if (dryRun)
        {
            _logger.LogInformation(
                "The retention purge (DRY RUN) would purge {Count} document image(s) created before {CutOff:u}, and {Audit} audit entry(s).",
                candidates.Count, cutOff, auditPending);

            return new RetentionPurgeResult
            {
                RanAtUtc = now,
                DryRun = true,
                CutOffUtc = cutOff,
                Examined = candidates.Count,
                AuditEntriesPendingPurge = (int)auditPending
            };
        }

        var failedPublicIds = new List<string>();
        var purged = 0;
        var auditEntries = new List<AuditLogEntry>();

        foreach (var document in candidates)
        {
            var publicIds = new[] { document.FrontImagePublicId, document.BackImagePublicId }
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!)
                .ToList();

            if (publicIds.Count == 0)
            {
                continue;
            }

            // STEP 1 - the durable delete. A failure is queued for a retry, and the
            // document is NOT cleared: the image would still be on the CDN.
            var failed = await _deletions.DeleteManyAsync(
                publicIds,
                ReasonRetentionPurge,
                ownerId: document.Id,
                cancellationToken);

            if (failed.Count > 0)
            {
                failedPublicIds.AddRange(failed);
                _logger.LogWarning(
                    "The image of the identity document {DocumentId} could not be purged; it stays queued for a retry.",
                    document.Id);

                continue;
            }

            // STEP 2 - the references are cleared. The metadata stays.
            await _documents.ClearImagesAsync(document.Id, document.UserId, cancellationToken);

            // STEP 3 - the audit entry. It records the FACT of the purge, never the
            // content of the document: no number, no name, no date of birth.
            auditEntries.Add(new AuditLogEntry
            {
                Action = AuditActionPurge,
                EntityType = "IdentityDocument",
                EntityId = document.Id,
                ActorId = null,
                ActorRole = "System",
                ChangedFields = new[] { "FrontImagePublicId", "BackImagePublicId" },
                OccurredAt = now,
                Detail = $"The images were erased by the retention policy (cut-off {cutOff:yyyy-MM-dd})."
            });

            purged++;
        }

        if (auditEntries.Count > 0)
        {
            await _auditLog.WriteManyAsync(auditEntries, cancellationToken);
        }

        // The audit trail is purged LAST, and only after its own entries were
        // written - otherwise the purge would erase the very record of what it did.
        var auditPurged = 0;
        if (auditCutOff is { } trailCutOff)
        {
            auditPurged = (int)await _auditLog.PurgeOlderThanAsync(trailCutOff, cancellationToken);

            if (auditPurged > 0)
            {
                _logger.LogInformation(
                    "The retention purge removed {Count} audit entry/entries older than {CutOff:u}.",
                    auditPurged, trailCutOff);
            }
        }

        _logger.LogInformation(
            "The retention purge examined {Examined} document(s) and erased the image(s) of {Purged}; {Failed} failed and stay queued for a retry.",
            candidates.Count, purged, failedPublicIds.Count);

        return new RetentionPurgeResult
        {
            RanAtUtc = now,
            DryRun = false,
            CutOffUtc = cutOff,
            Examined = candidates.Count,
            ImagesDeleted = purged,
            Failed = failedPublicIds.Count,
            AuditEntriesWritten = auditEntries.Count,
            AuditEntriesPurged = auditPurged,
            FailedPublicIds = failedPublicIds
        };
    }
}
