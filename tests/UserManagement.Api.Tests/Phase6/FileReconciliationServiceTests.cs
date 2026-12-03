using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Entities;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Phase6;

/// <summary>
/// Tests of the reconciliation report (Phase 6, audit finding P1-08).
///
/// <para>
/// The report answers the question "which images are on the CDN but not referenced by
/// any record any more?". Without it an orphaned PII copy is invisible - the database
/// does not point at it, so nothing reports it.
/// </para>
///
/// <para>
/// The most important property is a NEGATIVE one: the report must never list an asset
/// that a live record still references. A report that deletes would then delete a
/// live document.
/// </para>
/// </summary>
public class FileReconciliationServiceTests : MongoTestBase
{
    /// <summary>A Cloudinary double that holds a fixed set of assets.</summary>
    private sealed class StubCloudinary : ICloudinaryStorage
    {
        private readonly Dictionary<string, byte[]> _assets = new(StringComparer.Ordinal);

        public bool IsConfigured => true;

        public IReadOnlyCollection<string> StoredPublicIds => _assets.Keys;

        public void Seed(string publicId) => _assets[publicId] = new byte[] { 1, 2, 3 };

        public Task<CloudinaryUploadResult> UploadAsync(
            string folder, string fileNamePrefix, Stream source, string contentType,
            CancellationToken cancellationToken)
            => Task.FromResult(new CloudinaryUploadResult(
                $"{folder}/{fileNamePrefix}", 1, contentType, 3, 640, 480));

        public Task<CloudinaryUploadResult> MoveAsync(
            string sourcePublicId, string targetFolder, CancellationToken cancellationToken)
            => Task.FromResult(new CloudinaryUploadResult(
                $"{targetFolder}/{sourcePublicId.Split('/').Last()}", 2, "image/jpeg", 3, 640, 480));

        public Task<IReadOnlyList<string>> DeleteAsync(IEnumerable<string> publicIds, CancellationToken cancellationToken)
        {
            var failed = new List<string>();
            foreach (var publicId in publicIds.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
            {
                if (!_assets.Remove(publicId))
                {
                    failed.Add(publicId);
                }
            }

            return Task.FromResult<IReadOnlyList<string>>(failed);
        }

        public string BuildDeliveryUrl(string publicId) => $"https://res.cloudinary.com/test/{publicId}";

        public Task<CloudinaryDownloadResult?> DownloadAsync(string publicId, CancellationToken cancellationToken)
            => Task.FromResult<CloudinaryDownloadResult?>(null);

        public Task<IReadOnlyList<CloudinaryAssetInfo>> ListAssetsAsync(
            string folder, int maxResults = 200, CancellationToken cancellationToken = default)
        {
            var prefix = string.IsNullOrWhiteSpace(folder) ? string.Empty : folder.Trim('/') + "/";

            var assets = _assets.Keys
                .Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                .Select(id => new CloudinaryAssetInfo(id, "jpg", _assets[id].Length, null))
                .ToList();

            return Task.FromResult<IReadOnlyList<CloudinaryAssetInfo>>(assets);
        }
    }

    private FileReconciliationService CreateService(
        StubCloudinary cloudinary,
        IPendingFileDeletionRepository pending) =>
        new(cloudinary, Documents, pending, TimeProvider.System, NullLogger<FileReconciliationService>.Instance);

    private async Task<User> SeedLiveUserAsync()
    {
        var user = NewUser(
            $"live-{Guid.NewGuid():N}@example.com",
            $"09{string.Format("{0:D8}", Random.Shared.Next(0, 100_000_000))}");

        await Users.InsertAsync(user);
        return user;
    }

    [Fact]
    public async Task An_Asset_That_A_Live_Record_References_Is_Not_An_Orphan()
    {
        // THE critical negative property: the report must never list an asset that a
        // live record still points at.
        var user = await SeedLiveUserAsync();
        await Documents.InsertAsync(new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = DocumentType.CCCD,
            DocumentNumber = "001098123456",
            FrontImagePublicId = "identity-documents/live-front",
            BackImagePublicId = "identity-documents/live-back",
            CreatedAt = DateTime.UtcNow
        });

        var cloudinary = new StubCloudinary();
        cloudinary.Seed("identity-documents/live-front");
        cloudinary.Seed("identity-documents/live-back");

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        var service = CreateService(cloudinary, pending);

        var report = await service.ReconcileAsync(cancellationToken: CancellationToken.None);

        report.Orphans.Should().BeEmpty("both assets are referenced by a live record");
        report.ReferencedCount.Should().Be(2);
    }

    [Fact]
    public async Task An_Asset_That_No_Record_References_Is_Reported_As_An_Orphan()
    {
        var user = await SeedLiveUserAsync();
        await Documents.InsertAsync(new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = DocumentType.CCCD,
            DocumentNumber = "001098123456",
            FrontImagePublicId = "identity-documents/live-front",
            CreatedAt = DateTime.UtcNow
        });

        var cloudinary = new StubCloudinary();
        cloudinary.Seed("identity-documents/live-front");
        cloudinary.Seed("identity-documents/orphan-front");

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        var service = CreateService(cloudinary, pending);

        var report = await service.ReconcileAsync(cancellationToken: CancellationToken.None);

        report.Orphans.Should().HaveCount(1);
        report.Orphans[0].PublicId.Should().Be("identity-documents/orphan-front");
        report.Orphans[0].Kind.Should().Be("Cdn");
    }

    [Fact]
    public async Task The_Assets_Of_A_Soft_Deleted_User_Are_Reported_As_Orphans()
    {
        // The assets of a soft-deleted user are SUPPOSED to be gone, so they are
        // orphans - that is the whole point of the soft delete.
        var user = NewUser(
            $"deleted-{Guid.NewGuid():N}@example.com",
            $"09{string.Format("{0:D8}", Random.Shared.Next(0, 100_000_000))}",
            isDeleted: true);

        await Users.InsertAsync(user);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed("identity-documents/deleted-front");

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        var service = CreateService(cloudinary, pending);

        var report = await service.ReconcileAsync(cancellationToken: CancellationToken.None);

        report.Orphans.Should().HaveCount(1);
        report.Orphans[0].PublicId.Should().Be("identity-documents/deleted-front");
    }

    [Fact]
    public async Task A_Queued_Deletion_Is_Reported_As_An_Orphan()
    {
        var cloudinary = new StubCloudinary();

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        await pending.EnqueueAsync("identity-documents/queued", "DocumentDelete");

        var service = CreateService(cloudinary, pending);

        var report = await service.ReconcileAsync(cancellationToken: CancellationToken.None);

        report.Orphans.Should().HaveCount(1);
        report.Orphans[0].PublicId.Should().Be("identity-documents/queued");
        report.Orphans[0].Kind.Should().Be("PendingDeletion");
        report.PendingDeletions.Should().Be(1);
    }

    [Fact]
    public async Task An_Abandoned_Deletion_Is_Reported_As_A_Permanent_Orphan()
    {
        var cloudinary = new StubCloudinary();

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        await pending.EnqueueAsync("identity-documents/abandoned", "DocumentDelete");
        var record = (await pending.ListPendingAsync())[0];
        await pending.AbandonAsync(record.Id, DateTime.UtcNow);

        var service = CreateService(cloudinary, pending);

        var report = await service.ReconcileAsync(cancellationToken: CancellationToken.None);

        report.Orphans.Should().HaveCount(1);
        report.Orphans[0].Kind.Should().Be("AbandonedDeletion");
        report.AbandonedDeletions.Should().Be(1);
    }
}
