using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Phase6;

/// <summary>
/// Tests of the durable deletion queue (Phase 6, audit finding P1-08).
///
/// <para>
/// The rule under test: <b>a failed Cloudinary delete must never be forgotten.</b>
/// The old implementation logged the failure and moved on, which left a permanent
/// copy of an identity document on the CDN that nothing would ever remove. The queue
/// turns that failure into a durable obligation that a background job discharges.
/// </para>
///
/// <para>
/// The tests run against a real MongoDB (the connection string comes from
/// <c>MONGODB_TEST_URI</c>), because the durability IS the MongoDB write.
/// </para>
/// </summary>
public class FileDeletionQueueTests : MongoTestBase
{
    private IPendingFileDeletionRepository _pending = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
    }

    // =====================================================================
    // 1. The queue itself
    // =====================================================================

    [Fact]
    public async Task Enqueue_Stores_The_Public_Id_And_The_Reason()
    {
        var publicId = "user-management/identity-documents/abc/front-1";

        await _pending.EnqueueAsync(publicId, "DocumentDelete", Guid.NewGuid());

        var records = await _pending.ListPendingAsync();
        records.Should().HaveCount(1);
        records[0].PublicId.Should().Be(publicId);
        records[0].Reason.Should().Be("DocumentDelete");
    }

    [Fact]
    public async Task Enqueue_Is_Idempotent_For_The_Same_Public_Id()
    {
        // Two delete paths that race (or a retry that runs while the original request
        // is still in flight) must not create two records for the same asset: the
        // second one would stay in the queue forever.
        var publicId = "user-management/identity-documents/abc/front-1";

        await _pending.EnqueueAsync(publicId, "DocumentDelete");
        await _pending.EnqueueAsync(publicId, "UserSoftDelete");

        var records = await _pending.ListPendingAsync();
        records.Should().HaveCount(1);
        records[0].Reason.Should().Be("UserSoftDelete", "the last reason wins");
    }

    [Fact]
    public async Task Enqueue_Ignores_A_Blank_Public_Id()
    {
        await _pending.EnqueueAsync("   ", "DocumentDelete");

        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Complete_Removes_The_Record_From_The_Queue()
    {
        await _pending.EnqueueAsync("asset-1", "DocumentDelete");

        var records = await _pending.ListPendingAsync();
        await _pending.CompleteAsync(records[0].Id);

        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Complete_By_Public_Id_Removes_The_Record()
    {
        await _pending.EnqueueAsync("asset-1", "DocumentDelete");
        await _pending.EnqueueAsync("asset-2", "DocumentDelete");

        var removed = await _pending.CompleteByPublicIdAsync("asset-1");

        removed.Should().Be(1);
        var records = await _pending.ListPendingAsync();
        records.Should().HaveCount(1);
        records[0].PublicId.Should().Be("asset-2");
    }

    [Fact]
    public async Task RecordFailure_Increments_The_Attempt_Counter_And_Keeps_The_Record()
    {
        await _pending.EnqueueAsync("asset-1", "DocumentDelete");
        var record = (await _pending.ListPendingAsync())[0];

        await _pending.RecordFailureAsync(record.Id, "boom", DateTime.UtcNow);

        var reloaded = (await _pending.ListPendingAsync())[0];
        reloaded.AttemptCount.Should().Be(1);
        reloaded.LastError.Should().Be("boom");
        reloaded.LastAttemptAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Abandon_Keeps_The_Record_But_Takes_It_Out_Of_The_Retry_Queue()
    {
        await _pending.EnqueueAsync("asset-1", "DocumentDelete");
        var record = (await _pending.ListPendingAsync())[0];

        await _pending.AbandonAsync(record.Id, DateTime.UtcNow);

        // It is not retried any more...
        (await _pending.ListPendingAsync()).Should().BeEmpty();
        (await _pending.CountPendingAsync()).Should().Be(0);

        // ...but it is still counted as a permanent orphan.
        (await _pending.CountAbandonedAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ListPending_Returns_The_Oldest_Records_First()
    {
        await _pending.EnqueueAsync("asset-old", "DocumentDelete");
        await Task.Delay(10);
        await _pending.EnqueueAsync("asset-new", "DocumentDelete");

        var records = await _pending.ListPendingAsync();

        records[0].PublicId.Should().Be("asset-old");
    }

    // =====================================================================
    // 2. The deletion service - the durability contract
    // =====================================================================

    /// <summary>
    /// A Cloudinary double whose deletions can be made to fail.
    /// </summary>
    private sealed class FlakyCloudinary : ICloudinaryStorage
    {
        private readonly Dictionary<string, byte[]> _assets = new(StringComparer.Ordinal);

        public bool IsConfigured => true;

        /// <summary>The public ids whose deletion must fail.</summary>
        public HashSet<string> FailDeleteFor { get; } = new(StringComparer.Ordinal);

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
                if (FailDeleteFor.Contains(publicId) || !_assets.Remove(publicId))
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
            => Task.FromResult<IReadOnlyList<CloudinaryAssetInfo>>(Array.Empty<CloudinaryAssetInfo>());
    }

    private FileDeletionService CreateService(ICloudinaryStorage cloudinary) =>
        new(cloudinary, _pending, NullLogger<FileDeletionService>.Instance);

    [Fact]
    public async Task A_Successful_Delete_Leaves_Nothing_Behind_In_The_Queue()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");

        var service = CreateService(cloudinary);

        var deleted = await service.DeleteAsync("asset-1", FileDeletionService.ReasonDocumentDelete);

        deleted.Should().BeTrue();
        cloudinary.StoredPublicIds.Should().NotContain("asset-1");
        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_Failed_Delete_Leaves_A_Durable_Record_In_The_Queue()
    {
        // THE central rule of Phase 6: a Cloudinary outage during a delete must not
        // forget the obligation.
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");
        cloudinary.FailDeleteFor.Add("asset-1");

        var service = CreateService(cloudinary);

        var deleted = await service.DeleteAsync("asset-1", FileDeletionService.ReasonDocumentDelete);

        deleted.Should().BeFalse("the delete did not succeed");

        var records = await _pending.ListPendingAsync();
        records.Should().HaveCount(1);
        records[0].PublicId.Should().Be("asset-1");
        records[0].Reason.Should().Be(FileDeletionService.ReasonDocumentDelete);
    }

    [Fact]
    public async Task A_Blank_Public_Id_Is_Not_Queued()
    {
        var service = CreateService(new FlakyCloudinary());

        var deleted = await service.DeleteAsync("   ", FileDeletionService.ReasonDocumentDelete);

        deleted.Should().BeTrue();
        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DeleteMany_Queues_Every_Failure_And_Keeps_Going()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");
        cloudinary.Seed("asset-2");
        cloudinary.FailDeleteFor.Add("asset-1");

        var service = CreateService(cloudinary);

        var failures = await service.DeleteManyAsync(
            ["asset-1", "asset-2", null, "  "],
            FileDeletionService.ReasonUserSoftDelete);

        failures.Should().BeEquivalentTo(["asset-1"]);

        // The good one was deleted...
        cloudinary.StoredPublicIds.Should().NotContain("asset-2");

        // ...and the bad one is queued.
        var records = await _pending.ListPendingAsync();
        records.Should().HaveCount(1);
        records[0].PublicId.Should().Be("asset-1");
    }

    [Fact]
    public async Task A_Delete_That_Throws_Is_Queued_And_Does_Not_Propagate()
    {
        var cloudinary = new ThrowingCloudinary();
        var service = CreateService(cloudinary);

        var deleted = await service.DeleteAsync("asset-1", FileDeletionService.ReasonDocumentDelete);

        deleted.Should().BeFalse();
        (await _pending.CountPendingAsync()).Should().Be(1);
    }

    /// <summary>A Cloudinary double whose delete always throws.</summary>
    private sealed class ThrowingCloudinary : ICloudinaryStorage
    {
        public bool IsConfigured => true;

        public Task<CloudinaryUploadResult> UploadAsync(
            string folder, string fileNamePrefix, Stream source, string contentType,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CloudinaryUploadResult> MoveAsync(
            string sourcePublicId, string targetFolder, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> DeleteAsync(IEnumerable<string> publicIds, CancellationToken cancellationToken)
            => throw new HttpRequestException("Cloudinary is down.");

        public string BuildDeliveryUrl(string publicId) => $"https://res.cloudinary.com/test/{publicId}";

        public Task<CloudinaryDownloadResult?> DownloadAsync(string publicId, CancellationToken cancellationToken)
            => Task.FromResult<CloudinaryDownloadResult?>(null);

        public Task<IReadOnlyList<CloudinaryAssetInfo>> ListAssetsAsync(
            string folder, int maxResults = 200, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CloudinaryAssetInfo>>(Array.Empty<CloudinaryAssetInfo>());
    }
}
