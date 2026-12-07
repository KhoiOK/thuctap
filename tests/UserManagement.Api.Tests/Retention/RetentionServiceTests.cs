using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Data.Retention;
using UserManagement.Api.Entities;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Retention;

/// <summary>
/// Tests of the retention policy (F-07).
///
/// <para>
/// The retention policy is the mechanism that makes a legal obligation true instead
/// of merely intended, so the tests are written around the properties that matter:
/// </para>
///
/// <list type="number">
/// <item>the IMAGE is deleted,</item>
/// <item>the METADATA is kept - the organisation still needs the record of the
/// document long after it needs the image of it,</item>
/// <item>a document that is NOT old enough is left completely alone,</item>
/// <item>a FAILED deletion does not clear the references - otherwise the image would
/// stay on the CDN with nothing pointing at it, which is the exact orphan that
/// Phase 6 exists to eliminate,</item>
/// <item>the dry-run mode deletes nothing.</item>
/// </list>
/// </summary>
public class RetentionServiceTests : MongoTestBase
{
    /// <summary>A Cloudinary double whose delete can be made to fail on demand.</summary>
    private sealed class StubCloudinary : ICloudinaryStorage
    {
        private readonly HashSet<string> _assets = new(StringComparer.Ordinal);

        /// <summary>The public ids whose deletion always fails.</summary>
        public HashSet<string> FailingPublicIds { get; } = new(StringComparer.Ordinal);

        public bool IsConfigured => true;

        public IReadOnlyCollection<string> StoredPublicIds => _assets;

        public void Seed(string publicId) => _assets.Add(publicId);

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
                // The real Cloudinary treats the delete of a missing asset as a
                // SUCCESS - it is a no-op. Only an actual failure is reported back.
                // The stub has to behave the same way, or the retry of an already
                // deleted asset would look like a permanent failure.
                if (FailingPublicIds.Contains(publicId))
                {
                    failed.Add(publicId);
                    continue;
                }

                _assets.Remove(publicId);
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

    private RetentionService CreateService(
        StubCloudinary cloudinary,
        DataRetentionOptions? options = null,
        IPendingFileDeletionRepository? pending = null)
    {
        var effective = options ?? new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            PurgeEnabled = true,
            BatchSize = 200
        };

        pending ??= new PendingFileDeletionRepository(Context, TimeProvider.System);

        var deletions = new FileDeletionService(
            cloudinary,
            pending,
            NullLogger<FileDeletionService>.Instance);

        return new RetentionService(
            Documents,
            deletions,
            AuditLogs,
            Options.Create(effective),
            TimeProvider.System,
            NullLogger<RetentionService>.Instance);
    }

    /// <summary>
    /// Seeds a live user with an identity document whose image is older than the
    /// given number of days.
    /// </summary>
    private async Task<(User User, IdentityDocument Document)> SeedDocumentAsync(
        int ageInDays,
        string publicIdPrefix = "identity-documents/old")
    {
        var user = NewUser(
            $"retain-{Guid.NewGuid():N}@example.com",
            $"09{string.Format("{0:D8}", Random.Shared.Next(0, 100_000_000))}");

        await Users.InsertAsync(user);

        var document = new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = DocumentType.CCCD,
            // The (type, number) pair is globally unique - the index enforces it, so
            // every seeded document needs its own number.
            DocumentNumber = $"001098{Random.Shared.Next(100_000, 999_999)}",
            IssuedDate = new DateOnly(2020, 1, 1),
            ExpiryDate = new DateOnly(2030, 1, 1),
            FrontImagePublicId = $"{publicIdPrefix}-front",
            BackImagePublicId = $"{publicIdPrefix}-back",
            FrontImageVersion = 1,
            FrontImageWidth = 640,
            FrontImageHeight = 480,
            CreatedAt = DateTime.UtcNow.AddDays(-ageInDays)
        };

        await Documents.InsertAsync(document);

        return (user, document);
    }

    [Fact]
    public async Task An_Image_That_Is_Past_The_Retention_Period_Is_Deleted()
    {
        var (_, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary, new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.ImagesDeleted.Should().Be(1);
        result.Failed.Should().Be(0);
        cloudinary.StoredPublicIds.Should().BeEmpty("the image of a card past its retention is erased");
    }

    [Fact]
    public async Task The_Metadata_Of_A_Purged_Document_Is_Kept()
    {
        // THE crucial split: the image is deleted, the RECORD is kept. The
        // organisation needs the type, the number and the dates of a document long
        // after it needs the image of it.
        var (user, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary);

        await service.PurgeAsync(dryRun: false, CancellationToken.None);

        var stored = await Documents.GetByIdAsync(document.Id, user.Id, CancellationToken.None);

        stored.Should().NotBeNull("the document itself is NOT deleted - only its image");
        stored!.DocumentNumber.Should().Be(document.DocumentNumber);
        stored.DocumentType.Should().Be(DocumentType.CCCD);
        stored.IssuedDate.Should().Be(new DateOnly(2020, 1, 1));
        stored.ExpiryDate.Should().Be(new DateOnly(2030, 1, 1));
        stored.UserId.Should().Be(user.Id);
    }

    [Fact]
    public async Task The_Image_References_Of_A_Purged_Document_Are_Cleared()
    {
        var (user, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary);

        await service.PurgeAsync(dryRun: false, CancellationToken.None);

        var stored = await Documents.GetByIdAsync(document.Id, user.Id, CancellationToken.None);

        stored!.FrontImagePublicId.Should().BeEmpty();
        stored.BackImagePublicId.Should().BeNull();
        stored.FrontImageVersion.Should().BeNull();
        stored.FrontImageWidth.Should().BeNull();
    }

    [Fact]
    public async Task A_Document_That_Is_Not_Past_The_Retention_Period_Is_Left_Alone()
    {
        var (_, document) = await SeedDocumentAsync(ageInDays: 100);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary);

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.Examined.Should().Be(0);
        result.ImagesDeleted.Should().Be(0);
        cloudinary.StoredPublicIds.Should().HaveCount(2, "the image is still within its retention period");
    }

    [Fact]
    public async Task A_Failed_Deletion_Does_Not_Clear_The_References()
    {
        // The critical safety property. If the deletion fails and the references were
        // cleared anyway, the image would stay on the CDN with NOTHING pointing at it
        // - the exact orphan that Phase 6 exists to eliminate.
        var (user, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);
        cloudinary.FailingPublicIds.Add(document.FrontImagePublicId);

        var service = CreateService(cloudinary);

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.ImagesDeleted.Should().Be(0);
        result.Failed.Should().Be(1);
        result.FailedPublicIds.Should().Contain(document.FrontImagePublicId);

        var stored = await Documents.GetByIdAsync(document.Id, user.Id, CancellationToken.None);

        stored!.FrontImagePublicId.Should().Be(
            document.FrontImagePublicId,
            "the references must stay while the image is still on the CDN");
    }

    [Fact]
    public async Task A_Failed_Deletion_Is_Queued_For_A_Retry()
    {
        // The obligation must be DURABLE: a Cloudinary outage cannot lose the
        // obligation to erase the image.
        var (_, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);
        cloudinary.FailingPublicIds.Add(document.FrontImagePublicId);

        var pending = new PendingFileDeletionRepository(Context, TimeProvider.System);
        var service = CreateService(cloudinary, pending: pending);

        await service.PurgeAsync(dryRun: false, CancellationToken.None);

        var queued = await pending.ListPendingAsync();

        queued.Should().Contain(q => q.PublicId == document.FrontImagePublicId,
            "the failed delete is remembered and retried by the job of Phase 6");
    }

    [Fact]
    public async Task The_Dry_Run_Mode_Deletes_Nothing()
    {
        var (user, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary);

        var result = await service.PurgeAsync(dryRun: true, CancellationToken.None);

        result.DryRun.Should().BeTrue();
        result.Examined.Should().Be(1, "the dry run reports what it WOULD do");
        result.ImagesDeleted.Should().Be(0);
        cloudinary.StoredPublicIds.Should().HaveCount(2, "the dry run deletes nothing");

        var stored = await Documents.GetByIdAsync(document.Id, user.Id, CancellationToken.None);
        stored!.FrontImagePublicId.Should().Be(document.FrontImagePublicId);
    }

    [Fact]
    public async Task A_Purge_Writes_An_Audit_Entry_That_Carries_No_Personal_Data()
    {
        var (_, document) = await SeedDocumentAsync(ageInDays: 3000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary);

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.AuditEntriesWritten.Should().Be(1);

        var trail = await AuditLogs.ListForEntityAsync(
            "IdentityDocument", document.Id, limit: 100, cancellationToken: CancellationToken.None);

        trail.Should().HaveCount(1);
        trail[0].Action.Should().Be(RetentionService.AuditActionPurge);
        trail[0].ActorRole.Should().Be("System");

        // The audit trail is kept for years. It must never carry the number of the
        // card, the name of the person or the date of birth.
        var serialized = System.Text.Json.JsonSerializer.Serialize(trail[0]);
        serialized.Should().NotContain(document.DocumentNumber);
        serialized.Should().NotContain(document.FrontImagePublicId);
    }

    [Fact]
    public async Task A_Non_Positive_Retention_Period_Disables_The_Purge()
    {
        // A deployment with no legal obligation to erase keeps the images - the old
        // behaviour - and the purge does nothing.
        var (_, document) = await SeedDocumentAsync(ageInDays: 9000);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);
        cloudinary.Seed(document.BackImagePublicId!);

        var service = CreateService(cloudinary, new DataRetentionOptions
        {
            IdentityDocumentImageDays = 0,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.Examined.Should().Be(0);
        result.ImagesDeleted.Should().Be(0);
        cloudinary.StoredPublicIds.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_Images_Of_A_Soft_Deleted_User_Are_Not_Purged()
    {
        // The soft-delete path of Phase 2 already archives the documents and deletes
        // their assets. The retention policy must not race with it.
        var user = NewUser(
            $"deleted-{Guid.NewGuid():N}@example.com",
            $"09{string.Format("{0:D8}", Random.Shared.Next(0, 100_000_000))}",
            isDeleted: true);

        await Users.InsertAsync(user);

        var document = new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = DocumentType.CCCD,
            DocumentNumber = $"001098{Random.Shared.Next(100_000, 999_999)}",
            FrontImagePublicId = "identity-documents/deleted-front",
            CreatedAt = DateTime.UtcNow.AddDays(-3000)
        };

        await Documents.InsertAsync(document);

        var cloudinary = new StubCloudinary();
        cloudinary.Seed(document.FrontImagePublicId);

        var service = CreateService(cloudinary);

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.Examined.Should().Be(0);
        cloudinary.StoredPublicIds.Should().HaveCount(1);
    }

    [Fact]
    public async Task The_Purge_Stops_At_The_Batch_Size()
    {
        // A large backlog must not turn into one enormous run.
        for (var i = 0; i < 5; i++)
        {
            await SeedDocumentAsync(ageInDays: 3000, publicIdPrefix: $"identity-documents/batch-{i}");
        }

        var cloudinary = new StubCloudinary();

        var service = CreateService(cloudinary, new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            PurgeEnabled = true,
            BatchSize = 2
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.Examined.Should().Be(2, "the purge works in batches");
        result.ImagesDeleted.Should().Be(2);
    }

    [Fact]
    public async Task The_Audit_Trail_That_Outlived_Its_Period_Is_Purged()
    {
        // The trail is kept for years - but not for ever. The retention period of
        // the trail is its own, configurable value.
        var old = new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddDays(-4000)
        };

        var recent = new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow
        };

        await AuditLogs.WriteAsync(old);
        await AuditLogs.WriteAsync(recent);

        var cloudinary = new StubCloudinary();

        var service = CreateService(cloudinary, new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            AuditLogDays = 2555,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.AuditEntriesPurged.Should().Be(1);

        var remaining = await AuditLogs.ListForEntityAsync(
            "User", recent.EntityId, limit: 100, cancellationToken: CancellationToken.None);

        remaining.Should().HaveCount(1, "the recent entry is kept");
        remaining[0].OccurredAt.Should().BeCloseTo(recent.OccurredAt, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_Audit_Trail_Is_Never_Purged_When_The_Period_Is_Zero()
    {
        var old = new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddDays(-4000)
        };

        await AuditLogs.WriteAsync(old);

        var service = CreateService(new StubCloudinary(), new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            AuditLogDays = 0,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.AuditEntriesPurged.Should().Be(0);

        var remaining = await AuditLogs.ListForEntityAsync(
            "User", old.EntityId, limit: 100, cancellationToken: CancellationToken.None);

        remaining.Should().HaveCount(1, "a zero period means the trail is kept for ever");
    }

    [Fact]
    public async Task The_Audit_Trail_Is_Still_Purged_When_The_Image_Period_Is_Zero()
    {
        // The two policies are INDEPENDENT. A deployment with no obligation to erase
        // the images may still want the trail pruned - and the image policy must not
        // short-circuit it.
        await AuditLogs.WriteAsync(new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddDays(-4000)
        });

        var service = CreateService(new StubCloudinary(), new DataRetentionOptions
        {
            IdentityDocumentImageDays = 0,
            AuditLogDays = 2555,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: false, CancellationToken.None);

        result.ImagesDeleted.Should().Be(0);
        result.AuditEntriesPurged.Should().Be(1,
            "the image policy and the trail policy are independent");
    }

    [Fact]
    public async Task The_Dry_Run_Reports_The_Audit_Entries_That_Would_Be_Purged()
    {
        await AuditLogs.WriteAsync(new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow.AddDays(-4000)
        });

        var service = CreateService(new StubCloudinary(), new DataRetentionOptions
        {
            IdentityDocumentImageDays = 2555,
            AuditLogDays = 2555,
            PurgeEnabled = true
        });

        var result = await service.PurgeAsync(dryRun: true, CancellationToken.None);

        result.AuditEntriesPendingPurge.Should().Be(1);
        result.AuditEntriesPurged.Should().Be(0);
    }
}
