using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Phase6;

/// <summary>
/// Tests of the background job that drains the durable deletion queue (Phase 6).
///
/// <para>
/// The job is the safety net behind the two delete paths of the application: when a
/// Cloudinary delete fails, the job must pick the obligation up later and discharge
/// it as soon as Cloudinary is healthy again.
/// </para>
/// </summary>
public class FileDeletionRetryServiceTests : MongoTestBase
{
    private IPendingFileDeletionRepository _pending = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
    }

    /// <summary>
    /// A Cloudinary double whose deletions can be made to fail for specific public ids.
    /// </summary>
    private sealed class FlakyCloudinary : ICloudinaryStorage
    {
        private readonly Dictionary<string, byte[]> _assets = new(StringComparer.Ordinal);

        public bool IsConfigured => true;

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

    private ServiceProvider BuildProvider(ICloudinaryStorage cloudinary, int maxAttempts = 12)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(cloudinary);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Context);
        services.AddSingleton<IPendingFileDeletionRepository>(_pending);
        return services.BuildServiceProvider();
    }

    private FileDeletionRetryService CreateService(
        IServiceProvider provider,
        int maxAttempts = 12,
        int batchSize = 100) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new FileStorageMaintenanceOptions
            {
                MaxAttempts = maxAttempts,
                BatchSize = batchSize
            }),
            NullLogger<FileDeletionRetryService>.Instance);

    [Fact]
    public async Task The_Job_Deletes_The_Queued_Asset_And_Empties_The_Queue()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");

        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider);

        // The asset was queued by a failed delete.
        await _pending.EnqueueAsync("asset-1", "DocumentDelete");

        var deleted = await service.DrainQueueAsync(CancellationToken.None);

        deleted.Should().Be(1);
        cloudinary.StoredPublicIds.Should().NotContain("asset-1");
        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_Job_Retries_A_Failed_Delete_And_Succeeds_Later()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");
        cloudinary.FailDeleteFor.Add("asset-1");

        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider);

        await _pending.EnqueueAsync("asset-1", "DocumentDelete");

        // --- Run 1: Cloudinary is still down ---
        var first = await service.DrainQueueAsync(CancellationToken.None);

        first.Should().Be(0);
        (await _pending.CountPendingAsync()).Should().Be(1, "the obligation must survive the failed attempt");

        var afterFirst = (await _pending.ListPendingAsync())[0];
        afterFirst.AttemptCount.Should().Be(1);
        afterFirst.LastError.Should().NotBeNull();

        // --- Run 2: Cloudinary is healthy again ---
        cloudinary.FailDeleteFor.Clear();
        var second = await service.DrainQueueAsync(CancellationToken.None);

        second.Should().Be(1);
        cloudinary.StoredPublicIds.Should().NotContain("asset-1");
        (await _pending.CountPendingAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_Job_Abandons_A_Record_After_Too_Many_Attempts()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");
        cloudinary.FailDeleteFor.Add("asset-1");

        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider, maxAttempts: 3);

        await _pending.EnqueueAsync("asset-1", "DocumentDelete");

        // Three runs, each one failing.
        for (var i = 0; i < 3; i++)
        {
            await service.DrainQueueAsync(CancellationToken.None);
        }

        // The record is not retried any more...
        (await _pending.CountPendingAsync()).Should().Be(0);

        // ...but it is still reported as a permanent orphan.
        (await _pending.CountAbandonedAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_Job_Processes_A_Bounded_Batch()
    {
        var cloudinary = new FlakyCloudinary();
        for (var i = 0; i < 5; i++)
        {
            cloudinary.Seed($"asset-{i}");
        }

        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider, batchSize: 2);

        for (var i = 0; i < 5; i++)
        {
            await _pending.EnqueueAsync($"asset-{i}", "DocumentDelete");
        }

        var deleted = await service.DrainQueueAsync(CancellationToken.None);

        deleted.Should().Be(2, "the batch size must bound the work of one run");
        (await _pending.CountPendingAsync()).Should().Be(3);
    }

    [Fact]
    public async Task The_Job_Does_Nothing_When_The_Queue_Is_Empty()
    {
        var cloudinary = new FlakyCloudinary();
        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider);

        var deleted = await service.DrainQueueAsync(CancellationToken.None);

        deleted.Should().Be(0);
    }

    [Fact]
    public async Task The_Job_Does_Not_Touch_An_Abandoned_Record()
    {
        var cloudinary = new FlakyCloudinary();
        cloudinary.Seed("asset-1");

        await using var provider = BuildProvider(cloudinary);
        var service = CreateService(provider);

        await _pending.EnqueueAsync("asset-1", "DocumentDelete");
        var record = (await _pending.ListPendingAsync())[0];
        await _pending.AbandonAsync(record.Id, DateTime.UtcNow);

        var deleted = await service.DrainQueueAsync(CancellationToken.None);

        deleted.Should().Be(0);
        cloudinary.StoredPublicIds.Should().Contain("asset-1", "an abandoned asset must not be deleted by the job");
    }
}
