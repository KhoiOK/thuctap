using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;

namespace UserManagement.Api.FileStorage;

/// <summary>
/// The durable, retryable wrapper around the Cloudinary delete (Phase 6).
///
/// <para>
/// <b>The problem it solves.</b> The application removes a database row first and the
/// Cloudinary asset second. When the second step fails - a Cloudinary outage, a
/// timeout, a network hiccup - the asset stays on the CDN while no database row
/// points at it any more. That is a permanent, invisible copy of somebody's identity
/// document. The old code logged the failure and moved on, so the copy was never
/// removed and never reported.
/// </para>
///
/// <para>
/// <b>The contract.</b> Every delete of a business asset goes through this service:
///
/// <list type="number">
/// <item>The public id is written to the <c>pendingFileDeletions</c> collection
/// BEFORE the delete is attempted. From this moment on the obligation is durable.</item>
/// <item>The delete is attempted against Cloudinary.</item>
/// <item>On success the record is removed - the obligation is discharged.</item>
/// <item>On failure the record stays with its attempt counter, so
/// <see cref="FileDeletionRetryService"/> picks it up again later.</item>
/// </list>
///
/// Writing the record BEFORE the attempt is what closes the hole: a crash between
/// the write and the attempt leaves a record that will simply be retried (and the
/// retry of an already-deleted asset is a no-op, because Cloudinary reports a missing
/// asset as a success), while the opposite order would lose the obligation entirely.
/// </para>
///
/// <para>
/// <b>Deleting an asset that is still in use is impossible by construction.</b> The
/// queue only ever holds assets whose owning database record has ALREADY been
/// removed (or replaced). The service never deletes an asset that a live record
/// points at - see <see cref="DeleteAsync"/>.
/// </para>
/// </summary>
public interface IFileDeletionService
{
    /// <summary>
    /// Deletes an asset and guarantees that a failure is remembered and retried.
    ///
    /// <param name="publicId">The asset to delete. Ignored when it is blank.</param>
    /// <param name="reason">
    /// A technical marker of why the deletion was requested ("UserSoftDelete",
    /// "DocumentDelete", "DocumentReplace", "UploadCompensation"). It must never
    /// contain personal data.
    /// </param>
    /// <param name="ownerId">The id of the record that owned the asset, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>true</c> when the asset was deleted (or was already gone); <c>false</c> when
    /// the deletion failed and was queued for a retry.
    /// </returns>
    Task<bool> DeleteAsync(
        string? publicId,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes several assets. Each one is handled independently: a failure on one
    /// asset does not stop the others, and every failure is queued for a retry.
    /// </summary>
    /// <returns>The public ids whose deletion failed and was queued for a retry.</returns>
    Task<IReadOnlyList<string>> DeleteManyAsync(
        IEnumerable<string?> publicIds,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IFileDeletionService"/>.
/// </summary>
public sealed class FileDeletionService : IFileDeletionService
{
    /// <summary>The reason recorded for the assets of a deleted identity document.</summary>
    public const string ReasonDocumentDelete = "DocumentDelete";

    /// <summary>The reason recorded for the assets replaced by an update.</summary>
    public const string ReasonDocumentReplace = "DocumentReplace";

    /// <summary>The reason recorded for the assets of a soft-deleted user.</summary>
    public const string ReasonUserSoftDelete = "UserSoftDelete";

    /// <summary>
    /// The reason recorded for the assets that were uploaded but never linked to a
    /// record (the upload compensation).
    /// </summary>
    public const string ReasonUploadCompensation = "UploadCompensation";

    private readonly ICloudinaryStorage _cloudinary;
    private readonly IPendingFileDeletionRepository _pending;
    private readonly ILogger<FileDeletionService> _logger;

    public FileDeletionService(
        ICloudinaryStorage cloudinary,
        IPendingFileDeletionRepository pending,
        ILogger<FileDeletionService> logger)
    {
        _cloudinary = cloudinary;
        _pending = pending;
        _logger = logger;
    }

    public async Task<bool> DeleteAsync(
        string? publicId,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(publicId))
        {
            return true;
        }

        var id = publicId.Trim();

        // STEP 1 - the obligation becomes durable BEFORE the attempt. If the process
        // dies here, the record is already there and the retry job will finish the
        // job.
        await EnqueueAsync(id, reason, ownerId, cancellationToken);

        // STEP 2 - the attempt.
        var failed = await TryDeleteAsync(id, cancellationToken);

        if (failed.Count == 0)
        {
            // STEP 3 - the obligation is discharged.
            await CompleteAsync(id, cancellationToken);
            return true;
        }

        // STEP 4 - the record stays in the queue with its attempt counter.
        _logger.LogWarning(
            "The Cloudinary asset {PublicId} could not be deleted ({Reason}); it was queued for a retry.",
            id, reason);

        return false;
    }

    public async Task<IReadOnlyList<string>> DeleteManyAsync(
        IEnumerable<string?> publicIds,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();

        foreach (var publicId in publicIds)
        {
            if (string.IsNullOrWhiteSpace(publicId))
            {
                continue;
            }

            var deleted = await DeleteAsync(publicId, reason, ownerId, cancellationToken);
            if (!deleted)
            {
                failures.Add(publicId.Trim());
            }
        }

        return failures;
    }

    /// <summary>
    /// Enqueues a deletion without attempting it. Used by the paths that KNOW the
    /// asset is already gone - there is nothing to attempt, but the queue must still
    /// know about it for the reconciliation report.
    /// </summary>
    public async Task EnqueueAsync(
        string publicId,
        string reason,
        Guid? ownerId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _pending.EnqueueAsync(publicId, reason, ownerId, cancellationToken);
        }
        catch (Exception ex)
        {
            // The queue write failed. This is the one failure mode that cannot be
            // repaired by a retry, because the record that drives the retry is the
            // record that could not be written. It is logged at Error level so it
            // reaches the monitoring, and the delete is still attempted - losing the
            // asset is no worse than losing the queue entry, and the delete may well
            // succeed.
            _logger.LogError(ex,
                "The pending deletion of the asset {PublicId} could not be recorded. The delete is attempted anyway.",
                publicId);
        }
    }

    /// <summary>
    /// Removes the queue entry of an asset whose deletion succeeded.
    /// </summary>
    public async Task CompleteAsync(string publicId, CancellationToken cancellationToken)
    {
        try
        {
            await _pending.CompleteByPublicIdAsync(publicId, cancellationToken);
        }
        catch (Exception ex)
        {
            // The asset IS deleted, so a leftover queue record would only cause one
            // harmless extra delete attempt later. It is logged, not thrown.
            _logger.LogError(ex,
                "The queue entry of the deleted asset {PublicId} could not be removed. It will be retried once.",
                publicId);
        }
    }

    /// <summary>
    /// Performs the Cloudinary delete. It never throws: a failed delete is a queued
    /// obligation, not an exception for the caller.
    /// </summary>
    private async Task<IReadOnlyList<string>> TryDeleteAsync(string publicId, CancellationToken cancellationToken)
    {
        try
        {
            var failed = await _cloudinary.DeleteAsync(new[] { publicId }, cancellationToken);
            return failed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The Cloudinary asset {PublicId} could not be deleted.", publicId);
            return new[] { publicId };
        }
    }
}
