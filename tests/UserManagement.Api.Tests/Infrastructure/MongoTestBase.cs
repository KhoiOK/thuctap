using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Entities;
using Xunit;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// Base class for the tests that need a real MongoDB database. Each test class gets
/// its own database that is dropped when the class finishes, so the tests can run in
/// parallel without interfering with one another.
///
/// The MongoDB server is NOT started by the tests. The connection string comes from the
/// <c>MONGODB_TEST_URI</c> environment variable and falls back to
/// <c>mongodb://127.0.0.1:27017</c>.
/// </summary>
public abstract class MongoTestBase : IAsyncLifetime
{
    protected static string MongoConnectionString =>
        Environment.GetEnvironmentVariable("MONGODB_TEST_URI")
        ?? "mongodb://127.0.0.1:27017";

    public string DatabaseName { get; } = $"UserManagementDb_Test_{Guid.NewGuid():N}";

    protected IMongoClient Client { get; private set; } = null!;

    protected IMongoDbContext Context { get; private set; } = null!;

    protected IUserRepository Users { get; private set; } = null!;

    protected IIdentityDocumentRepository Documents { get; private set; } = null!;

    protected IOcrExtractionResultRepository Scans { get; private set; } = null!;

    protected IDeletedIdentityDocumentRepository Quarantine { get; private set; } = null!;

    protected IAuditLogRepository AuditLogs { get; private set; } = null!;

    public virtual async Task InitializeAsync()
    {
        var settings = MongoClientSettings.FromConnectionString(MongoConnectionString);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
        settings.ConnectTimeout = TimeSpan.FromSeconds(10);

        Client = new MongoClient(settings);
        Context = new MongoDbContext(Client, new MongoDbOptions { DatabaseName = DatabaseName });

        Users = new UserRepository(Context);
        Documents = new IdentityDocumentRepository(Context);
        Scans = new OcrExtractionResultRepository(Context);
        Quarantine = new DeletedIdentityDocumentRepository(
            Context, NullLogger<DeletedIdentityDocumentRepository>.Instance);
        AuditLogs = new AuditLogRepository(Context, NullLogger<AuditLogRepository>.Instance);

        // The indexes are what enforce the uniqueness rules - they must exist in the
        // tests too, otherwise the constraint tests would prove nothing.
        var initializer = new MongoIndexInitializer(
            Context,
            NullLogger<MongoIndexInitializer>.Instance);
        await initializer.InitializeAsync();
    }

    public virtual async Task DisposeAsync()
    {
        if (Client is not null)
        {
            try
            {
                await Client.DropDatabaseAsync(DatabaseName);
            }
            catch
            {
                // Best effort - a leftover test database must never fail the suite.
            }
        }
    }

    /// <summary>Creates an active user with the given e-mail and phone number.</summary>
    protected static User NewUser(
        string email,
        string phone,
        string name = "Nguyen Van A",
        bool isDeleted = false)
    {
        var createdAt = DateTime.UtcNow;
        return new User
        {
            Id = Guid.NewGuid(),
            FullName = name,
            FullNameSearch = User.BuildFullNameSearch(name),
            Email = email.ToLowerInvariant(),
            PhoneNumber = phone,
            CreatedAt = createdAt,
            IsDeleted = isDeleted,
            DeletedAt = isDeleted ? createdAt : null
        };
    }
}
