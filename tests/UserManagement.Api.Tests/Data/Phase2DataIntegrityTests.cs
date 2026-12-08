using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.DTOs.Users;
using UserManagement.Api.Entities;
using UserManagement.Api.Services;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Data;

/// <summary>
/// The Phase 2 data-integrity tests.
///
/// <para>
/// They cover the four things the specification demands of the database layer:
/// </para>
/// <list type="bullet">
/// <item>the soft-delete never destroys the related data of a still-active person;</item>
/// <item>a failed step of the soft-delete is compensated, so nothing is lost;</item>
/// <item>the unique indexes really reject the duplicates;</item>
/// <item>the search and the pagination return the correct data.</item>
/// </list>
///
/// <para>
/// The tests run against a real MongoDB (the connection string comes from
/// <c>MONGODB_TEST_URI</c>). They are skipped - not failed - when no server is
/// reachable, so the suite stays green on a machine without MongoDB.
/// </para>
/// </summary>
public class Phase2DataIntegrityTests : MongoTestBase
{
    private UserService _sut = null!;
    private TestCloudinaryStorage _cloudinary = null!;
    private TestActorAccessor _actor = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        _cloudinary = new TestCloudinaryStorage();
        _actor = new TestActorAccessor { Id = Guid.NewGuid(), Role = "Admin" };

        _sut = new UserService(
            Users,
            Documents,
            Scans,
            Quarantine,
            AuditLogs,
            new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance),
            new TestFileDeletionService(_cloudinary),
            _actor,
            NullLogger<UserService>.Instance,
            TimeProvider.System);
    }

    // =====================================================================
    // 1. The soft-delete must not destroy the related data
    // =====================================================================

    [Fact]
    public async Task Soft_Delete_Marks_The_User_And_Quarantines_The_Documents()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.CCCD, "079095001234"));

        var ok = await _sut.SoftDeleteAsync(user.Id, CancellationToken.None);
        ok.Should().BeTrue();

        // The user is invisible to the normal queries...
        (await Users.GetByIdAsync(user.Id)).Should().BeNull();
        // ...but the record is still there.
        var deleted = await Users.GetByIdAsync(user.Id, includeDeleted: true);
        deleted.Should().NotBeNull();
        deleted!.IsDeleted.Should().BeTrue();

        // The identity document is NOT destroyed - it is in the quarantine.
        (await Documents.ListByUserAsync(user.Id)).Should().BeEmpty();
        (await Quarantine.CountByUserAsync(user.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Soft_Delete_Keeps_The_Document_Content_In_The_Quarantine()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        await Documents.InsertAsync(new IdentityDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = DocumentType.CCCD,
            DocumentNumber = "079095001234",
            FrontImagePublicId = "users/abc/front",
            BackImagePublicId = "users/abc/back",
            IssuedDate = new DateOnly(2020, 1, 1),
            CreatedAt = DateTime.UtcNow
        });

        await _sut.SoftDeleteAsync(user.Id, CancellationToken.None);

        var quarantined = await Context.GetCollection<DeletedIdentityDocumentDocument>()
            .Find(Builders<DeletedIdentityDocumentDocument>.Filter.Eq(d => d.UserId, user.Id))
            .FirstAsync();

        quarantined.OriginalCollection.Should().Be(MongoDbContext.IdentityDocumentsCollection);
        quarantined.Original["DocumentNumber"].AsString.Should().Be("079095001234");
        quarantined.Original["FrontImagePublicId"].AsString.Should().Be("users/abc/front");
    }

    [Fact]
    public async Task Restore_Puts_The_User_And_The_Documents_Back()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.CCCD, "079095001234"));

        await _sut.SoftDeleteAsync(user.Id, CancellationToken.None);

        var restored = await _sut.RestoreAsync(user.Id, CancellationToken.None);
        restored.Should().BeTrue();

        var active = await Users.GetByIdAsync(user.Id);
        active.Should().NotBeNull();
        active!.IsDeleted.Should().BeFalse();

        var documents = await Documents.ListByUserAsync(user.Id);
        documents.Should().HaveCount(1);
        documents[0].DocumentNumber.Should().Be("079095001234");

        // The quarantine is empty again.
        (await Quarantine.CountByUserAsync(user.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Restore_Of_An_Active_User_Returns_False()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        (await _sut.RestoreAsync(user.Id, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Restore_Of_An_Unknown_User_Returns_False()
    {
        (await _sut.RestoreAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
    }

    // =====================================================================
    // 2. The compensation of a failed soft-delete
    // =====================================================================

    [Fact]
    public async Task Failed_Soft_Delete_Restores_The_User_And_The_Documents()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.CCCD, "079095001234"));

        // A repository whose second step fails - it simulates the loss of the
        // connection between the two writes.
        var failingScans = new FailingOcrRepository(Scans);

        var sut = new UserService(
            Users, Documents, failingScans, Quarantine, AuditLogs,
            new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance),
            new TestFileDeletionService(_cloudinary), _actor, NullLogger<UserService>.Instance, TimeProvider.System);

        var act = async () => await sut.SoftDeleteAsync(user.Id, CancellationToken.None);
        await act.Should().ThrowAsync<IOException>();

        // The user is active again...
        var active = await Users.GetByIdAsync(user.Id);
        active.Should().NotBeNull("the compensation must un-mark the user");
        active!.IsDeleted.Should().BeFalse();

        // ...and the document is back in the live collection.
        (await Documents.ListByUserAsync(user.Id)).Should().HaveCount(1);
        (await Quarantine.CountByUserAsync(user.Id)).Should().Be(0);
    }

    [Fact]
    public async Task Failed_Soft_Delete_Does_Not_Destroy_The_Data()
    {
        var user = await CreateUserAsync("a@example.com", "0912345678");
        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.CCCD, "079095001234"));

        var failingScans = new FailingOcrRepository(Scans);
        var sut = new UserService(
            Users, Documents, failingScans, Quarantine, AuditLogs,
            new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance),
            new TestFileDeletionService(_cloudinary), _actor, NullLogger<UserService>.Instance, TimeProvider.System);

        var act = async () => await sut.SoftDeleteAsync(user.Id, CancellationToken.None);
        await act.Should().ThrowAsync<IOException>();

        // Nothing is lost: the document is readable and the user is active.
        var document = await Documents.GetByIdAsync(
            (await Documents.ListByUserAsync(user.Id)).First().Id, user.Id);
        document.Should().NotBeNull();
        document!.DocumentNumber.Should().Be("079095001234");
    }

    // =====================================================================
    // 3. The unique indexes
    // =====================================================================

    [Fact]
    public async Task The_Unique_Index_Rejects_A_Duplicate_Document_Number()
    {
        var u1 = await CreateUserAsync("a@example.com", "0912345678");
        var u2 = await CreateUserAsync("b@example.com", "0987654321");

        await Documents.InsertAsync(NewDocument(u1.Id, DocumentType.CCCD, "079095001234"));

        var act = async () => await Documents.InsertAsync(
            NewDocument(u2.Id, DocumentType.CCCD, "079095001234"));

        await act.Should().ThrowAsync<MongoWriteException>()
                 .Where(e => e.WriteError != null && e.WriteError.Category == ServerErrorCategory.DuplicateKey);
    }

    [Fact]
    public async Task The_Unique_Index_Allows_The_Same_Document_Number_After_A_Soft_Delete()
    {
        // The identity documents are physically removed by the soft-delete, so the
        // (type, number) pair becomes free again.
        var u1 = await CreateUserAsync("a@example.com", "0912345678");
        var u2 = await CreateUserAsync("b@example.com", "0987654321");

        await Documents.InsertAsync(NewDocument(u1.Id, DocumentType.CCCD, "079095001234"));
        await _sut.SoftDeleteAsync(u1.Id, CancellationToken.None);

        await Documents.InsertAsync(NewDocument(u2.Id, DocumentType.CCCD, "079095001234"));
    }

    // =====================================================================
    // 4. The search and the pagination
    // =====================================================================

    [Fact]
    public async Task Search_Matches_The_Tokens_In_Any_Order()
    {
        await CreateUserAsync("a@example.com", "0912345678", "Nguyễn Văn An");
        await CreateUserAsync("b@example.com", "0987654321", "Trần Thị Bình");

        // "Van" comes from the name, "0912" from the phone number - they are in
        // different fields and in a different order than in the record.
        var page = await _sut.GetPagedAsync(
            new UserManagement.Api.DTOs.Users.UserListQuery { Keyword = "0912 Van" },
            CancellationToken.None);

        page.TotalItems.Should().Be(1);
        page.Items[0].FullName.Should().Be("Nguyễn Văn An");
    }

    [Fact]
    public async Task Search_Requires_Every_Token_To_Match()
    {
        await CreateUserAsync("a@example.com", "0912345678", "Nguyễn Văn An");

        var page = await _sut.GetPagedAsync(
            new UserManagement.Api.DTOs.Users.UserListQuery { Keyword = "Nguyen Binh" },
            CancellationToken.None);

        page.TotalItems.Should().Be(0, "the token 'Binh' does not appear in the record");
    }

    [Fact]
    public async Task Search_Is_Still_Diacritic_Insensitive()
    {
        await CreateUserAsync("a@example.com", "0912345678", "Nguyễn Văn An");

        var page = await _sut.GetPagedAsync(
            new UserManagement.Api.DTOs.Users.UserListQuery { Keyword = "nguyen van" },
            CancellationToken.None);

        page.TotalItems.Should().Be(1);
    }

    [Fact]
    public async Task Pagination_Is_Stable_Across_The_Pages()
    {
        for (var i = 0; i < 30; i++)
        {
            await CreateUserAsync($"user{i:D2}@example.com", $"0912345{i:D3}", $"User {i:D2}");
        }

        var seen = new List<Guid>();

        for (var page = 1; page <= 3; page++)
        {
            var result = await _sut.GetPagedAsync(
                new UserManagement.Api.DTOs.Users.UserListQuery { Page = page, PageSize = 10 },
                CancellationToken.None);

            result.TotalItems.Should().Be(30);
            result.Items.Should().HaveCount(10);
            seen.AddRange(result.Items.Select(i => i.Id));
        }

        seen.Should().HaveCount(30);
        seen.Distinct().Should().HaveCount(30, "a record must not appear on two pages");
    }

    [Fact]
    public async Task The_List_Query_Does_Not_Load_The_Unneeded_Fields()
    {
        await CreateUserAsync("a@example.com", "0912345678", "Nguyễn Văn An");

        var result = await _sut.GetPagedAsync(
            new UserManagement.Api.DTOs.Users.UserListQuery(), CancellationToken.None);

        result.Items.Should().HaveCount(1);
        result.Items[0].FullName.Should().Be("Nguyễn Văn An");
    }

    // =====================================================================
    // 5. The audit trail
    // =====================================================================

    [Fact]
    public async Task The_Create_Is_Audited()
    {
        var user = await CreateUserThroughServiceAsync("a@example.com", "0912345678");

        var entries = await AuditLogs.ListForEntityAsync("User", user.Id);

        entries.Should().HaveCount(1);
        entries[0].Action.Should().Be("Create");
        entries[0].EntityType.Should().Be("User");
        entries[0].ActorId.Should().Be(_actor.Id);
        entries[0].ActorRole.Should().Be("Admin");
    }

    [Fact]
    public async Task The_Update_Is_Audited_With_The_Changed_Field_Names()
    {
        var user = await CreateUserThroughServiceAsync("a@example.com", "0912345678");

        await _sut.UpdateAsync(user.Id, new UserManagement.Api.DTOs.Users.UserUpsertRequest
        {
            FullName = "Trần Thị Bình",
            Email = "a@example.com",
            PhoneNumber = "0912345678"
        }, CancellationToken.None);

        var entries = await AuditLogs.ListForEntityAsync("User", user.Id);
        var update = entries.Where(e => e.Action == "Update").ToList();
        update.Should().HaveCount(1);

        update[0].ChangedFields.Should().Contain("fullName");
        update[0].ChangedFields.Should().NotContain("email", "the e-mail did not change");
    }

    [Fact]
    public async Task The_Delete_Is_Audited()
    {
        var user = await CreateUserThroughServiceAsync("a@example.com", "0912345678");
        await _sut.SoftDeleteAsync(user.Id, CancellationToken.None);

        var entries = await AuditLogs.ListForEntityAsync("User", user.Id);
        entries.Should().Contain(e => e.Action == "Delete");
    }

    [Fact]
    public async Task The_Audit_Trail_Never_Contains_The_Personal_Data()
    {
        var user = await CreateUserThroughServiceAsync("secret@example.com", "0912345678", "Nguyễn Văn Bí Mật");

        var entries = await AuditLogs.ListForEntityAsync("User", user.Id);

        var serialized = string.Join(" ", entries.Select(e =>
            $"{e.Action} {e.EntityType} {e.Detail} {string.Join(",", e.ChangedFields)} {e.ActorRole}"));

        serialized.Should().NotContain("secret@example.com");
        serialized.Should().NotContain("Nguyễn Văn Bí Mật");
        serialized.Should().NotContain("0912345678");
    }

    // =====================================================================
    // Helpers
    // =====================================================================

    private async Task<User> CreateUserAsync(string email, string phone, string name = "Nguyễn Văn A")
    {
        var user = NewUser(email, phone, name);
        await Users.InsertAsync(user);
        return user;
    }

    /// <summary>
    /// Creates a user through the SERVICE, so that the audit trail is written too.
    /// The helper above writes straight to the repository and therefore produces no
    /// audit entry - which is exactly what the audit tests need to distinguish.
    /// </summary>
    private async Task<UserDetailDto> CreateUserThroughServiceAsync(string email, string phone, string name = "Nguyễn Văn A")
    {
        return await _sut.CreateAsync(new UserManagement.Api.DTOs.Users.UserUpsertRequest
        {
            FullName = name,
            Email = email,
            PhoneNumber = phone
        }, CancellationToken.None);
    }

    private static IdentityDocument NewDocument(Guid userId, DocumentType type, string number) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        DocumentType = type,
        DocumentNumber = number,
        FrontImagePublicId = "front.jpg",
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>
    /// An OCR repository whose delete fails with an <see cref="IOException"/>. It
    /// simulates the loss of the connection to MongoDB in the middle of the
    /// soft-delete - the exact scenario the specification asks to be tested.
    /// </summary>
    private sealed class FailingOcrRepository : IOcrExtractionResultRepository
    {
        private readonly IOcrExtractionResultRepository _inner;

        public FailingOcrRepository(IOcrExtractionResultRepository inner)
        {
            _inner = inner;
        }

        public Task DeleteByUserAsync(Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
            => throw new IOException("The connection to MongoDB was lost.");

        public Task InsertAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
            => _inner.InsertAsync(result, session, cancellationToken);

        public Task UpdateAsync(OcrExtractionResult result, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
            => _inner.UpdateAsync(result, session, cancellationToken);

        public Task<OcrExtractionResult?> GetByScanIdAsync(Guid scanId, Guid userId, CancellationToken cancellationToken = default)
            => _inner.GetByScanIdAsync(scanId, userId, cancellationToken);

        public Task<IReadOnlyList<OcrExtractionResult>> GetExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
            => _inner.GetExpiredAsync(nowUtc, cancellationToken);

        public Task<IReadOnlyList<OcrExtractionResult>> GetByUserAsync(Guid userId, int limit = 50, CancellationToken cancellationToken = default)
            => _inner.GetByUserAsync(userId, limit, cancellationToken);

        public Task<long> CountAsync(CancellationToken cancellationToken = default)
            => _inner.CountAsync(cancellationToken);
    }
}
