using FluentAssertions;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Data;

/// <summary>
/// Integration tests for the MongoDB data layer. They connect to a real MongoDB
/// instance because the unique partial indexes cannot be exercised against an
/// in-memory double. The test database is created fresh for each test class and
/// dropped on disposal so the suite is self-contained.
///
/// The MongoDB server is not started by the tests - the connection string comes from
/// the <c>MONGODB_TEST_URI</c> environment variable (fallback:
/// <c>mongodb://127.0.0.1:27017</c>).
/// </summary>
public class DatabaseConstraintTests : MongoTestBase
{
    // ---------- BR-01 / UX_Users_Email ----------

    [Fact]
    public async Task Duplicate_Email_On_Active_User_Is_Rejected()
    {
        await Users.InsertAsync(NewUser("a@example.com", "0912345678"));

        // The unique partial index (isDeleted = false) must reject the second insert.
        // The e-mail is written in a different case on purpose: the value is
        // normalized to lower case before it is stored, so it collides as well.
        Func<Task> act = async () => await Users.InsertAsync(NewUser("A@example.COM", "0987654321"));

        await act.Should().ThrowAsync<MongoWriteException>()
                 .Where(e => e.WriteError != null && e.WriteError.Category == ServerErrorCategory.DuplicateKey);
    }

    [Fact]
    public async Task Email_Can_Be_Reused_After_Soft_Delete()
    {
        var first = NewUser("a@example.com", "0912345678");
        await Users.InsertAsync(first);

        await Users.SoftDeleteAsync(first.Id, DateTime.UtcNow);

        // The partial filter excludes the soft-deleted document, so the e-mail is free again.
        await Users.InsertAsync(NewUser("a@example.com", "0987654321"));

        var all = await Context.GetCollection<UserDocument>()
            .Find(Builders<UserDocument>.Filter.Empty)
            .ToListAsync();
        all.Should().HaveCount(2);
    }

    // ---------- BR-02 / UX_Users_PhoneNumber ----------

    [Fact]
    public async Task Duplicate_PhoneNumber_On_Active_User_Is_Rejected()
    {
        await Users.InsertAsync(NewUser("a@example.com", "0912345678"));

        Func<Task> act = async () => await Users.InsertAsync(NewUser("c@example.com", "0912345678"));

        await act.Should().ThrowAsync<MongoWriteException>()
                 .Where(e => e.WriteError != null && e.WriteError.Category == ServerErrorCategory.DuplicateKey);
    }

    // ---------- Soft-delete filter (replaces the EF Core global query filter) ----------

    [Fact]
    public async Task Active_Filter_Hides_Soft_Deleted_Users()
    {
        var u1 = NewUser("a@example.com", "0912345678");
        var u2 = NewUser("b@example.com", "0987654321");
        await Users.InsertAsync(u1);
        await Users.InsertAsync(u2);

        await Users.SoftDeleteAsync(u1.Id, DateTime.UtcNow);

        var visible = await Users.GetByIdAsync(u1.Id);
        visible.Should().BeNull("a soft-deleted user must be hidden by the normal queries");

        var stillThere = await Users.GetByIdAsync(u1.Id, includeDeleted: true);
        stillThere.Should().NotBeNull();

        var all = await Context.GetCollection<UserDocument>()
            .Find(Builders<UserDocument>.Filter.Empty)
            .ToListAsync();
        all.Should().HaveCount(2);
    }

    // ---------- BR-06: UX_IdentityDocuments_UserId_DocumentType ----------

    [Fact]
    public async Task User_Cannot_Have_Two_Documents_Of_Same_Type()
    {
        var user = NewUser("a@example.com", "0912345678");
        await Users.InsertAsync(user);

        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.CCCD, "079095001234", "x.jpg"));

        Func<Task> act = async () => await Documents.InsertAsync(
            NewDocument(user.Id, DocumentType.CCCD, "079095001235", "y.jpg"));

        await act.Should().ThrowAsync<MongoWriteException>()
                 .Where(e => e.WriteError != null && e.WriteError.Category == ServerErrorCategory.DuplicateKey);
    }

    // ---------- BR-11: UX_IdentityDocuments_Type_Number ----------

    [Fact]
    public async Task Duplicate_Document_Number_Across_Users_Is_Rejected()
    {
        var u1 = NewUser("a@example.com", "0912345678");
        var u2 = NewUser("b@example.com", "0987654321");
        await Users.InsertAsync(u1);
        await Users.InsertAsync(u2);

        await Documents.InsertAsync(NewDocument(u1.Id, DocumentType.CCCD, "079095001234", "a.jpg"));

        Func<Task> act = async () => await Documents.InsertAsync(
            NewDocument(u2.Id, DocumentType.CCCD, "079095001234", "b.jpg"));

        await act.Should().ThrowAsync<MongoWriteException>()
                 .Where(e => e.WriteError != null && e.WriteError.Category == ServerErrorCategory.DuplicateKey);
    }

    [Fact]
    public async Task Same_Document_Number_Allowed_For_Different_Document_Types()
    {
        var u1 = NewUser("a@example.com", "0912345678");
        await Users.InsertAsync(u1);

        await Documents.InsertAsync(NewDocument(u1.Id, DocumentType.CCCD, "079095001234", "a.jpg"));
        await Documents.InsertAsync(NewDocument(u1.Id, DocumentType.CMND, "079095001234", "b.jpg"));
    }

    // ---------- Referential integrity ----------

    [Fact]
    public async Task Deleting_A_User_Does_Not_Delete_Its_Documents_Automatically()
    {
        // The SQL Server schema used ON DELETE RESTRICT: the database refuses to delete
        // a user that still has documents. MongoDB has no foreign keys, so the
        // application is responsible for deleting the dependents first (see
        // UserService.SoftDeleteAsync). This test documents that the repository does
        // NOT cascade on its own - the service does it explicitly.
        var user = NewUser("a@example.com", "0912345678");
        await Users.InsertAsync(user);

        await Documents.InsertAsync(NewDocument(user.Id, DocumentType.Passport, "B1234567", "p.jpg"));

        // Hard-deleting the user leaves the documents behind - the repository never
        // removes them implicitly.
        var deleted = await Context.GetCollection<UserDocument>()
            .DeleteOneAsync(Builders<UserDocument>.Filter.Eq(u => u.Id, user.Id));
        deleted.DeletedCount.Should().Be(1);

        var orphans = await Documents.CountByUserAsync(user.Id);
        orphans.Should().Be(1, "the repository must not cascade - the service removes the dependents explicitly");
    }

    // ---------- Helpers ----------

    private static IdentityDocument NewDocument(
        Guid userId,
        DocumentType type,
        string number,
        string frontPublicId) => new()
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            DocumentType = type,
            DocumentNumber = number,
            FrontImagePublicId = frontPublicId,
            CreatedAt = DateTime.UtcNow
        };
}
