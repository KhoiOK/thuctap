using UserManagement.Api.FileStorage;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// In-memory <see cref="IFileDeletionService"/> used by the tests that are not about
/// the deletion queue itself.
///
/// <para>
/// It forwards the deletion to the Cloudinary double and remembers the failures, so
/// the tests that care about the DATABASE behaviour (a soft delete, an upload
/// compensation) do not need a MongoDB collection for the queue.
/// </para>
///
/// <para>
/// The behaviour of the real queue is covered by
/// <c>Phase6/FileDeletionQueueTests.cs</c>.
/// </para>
/// </summary>
internal sealed class TestFileDeletionService : IFileDeletionService
{
    private readonly ICloudinaryStorage _cloudinary;

    public TestFileDeletionService(ICloudinaryStorage cloudinary) => _cloudinary = cloudinary;

    /// <summary>The public ids whose deletion was requested.</summary>
    public List<string> RequestedDeletions { get; } = [];

    /// <summary>The reasons that were recorded, in the order of the requests.</summary>
    public List<string> Reasons { get; } = [];

    /// <summary>When true, every deletion is reported as failed.</summary>
    public bool FailEverything { get; set; }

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

        RequestedDeletions.Add(publicId.Trim());
        Reasons.Add(reason);

        if (FailEverything)
        {
            return false;
        }

        var failed = await _cloudinary.DeleteAsync([publicId.Trim()], cancellationToken);
        return failed.Count == 0;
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
}
