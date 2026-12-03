using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Abstraction over the MongoDB database used by the repositories. It replaces the
/// EF Core <c>DbContext</c>: instead of <c>DbSet&lt;T&gt;</c> it exposes typed
/// collections, and it owns the single <see cref="IMongoClient"/> of the application.
/// </summary>
public interface IMongoDbContext
{
    /// <summary>The underlying database.</summary>
    IMongoDatabase Database { get; }

    /// <summary>The client used to create sessions for transactions.</summary>
    IMongoClient Client { get; }

    /// <summary>Returns the typed collection for the given document type.</summary>
    IMongoCollection<TDocument> GetCollection<TDocument>();
}

/// <summary>
/// Default <see cref="IMongoDbContext"/> implementation. The <see cref="IMongoClient"/>
/// is a singleton (the driver maintains its own connection pool), the context itself is
/// registered as a singleton as well because it holds no per-request state.
/// </summary>
public sealed class MongoDbContext : IMongoDbContext
{
    /// <summary>Name of the collection holding the users.</summary>
    public const string UsersCollection = "users";

    /// <summary>Name of the collection holding the identity documents.</summary>
    public const string IdentityDocumentsCollection = "identityDocuments";

    /// <summary>Name of the collection holding the OCR scan audit trail.</summary>
    public const string OcrExtractionResultsCollection = "ocrExtractionResults";

    /// <summary>Name of the collection holding the operator login accounts.</summary>
    public const string AccountsCollection = "accounts";

    /// <summary>Name of the collection holding the hashed refresh tokens.</summary>
    public const string RefreshTokensCollection = "refreshTokens";

    /// <summary>Name of the collection holding the durable audit trail (Phase 2).</summary>
    public const string AuditLogsCollection = "auditLogs";

    /// <summary>
    /// Name of the collection holding the identity documents that were quarantined by a
    /// soft-delete. They are moved here (not destroyed) so that the operation is
    /// reversible (Phase 2).
    /// </summary>
    public const string DeletedIdentityDocumentsCollection = "deletedIdentityDocuments";

    /// <summary>
    /// Name of the collection holding the answers of the requests that carried an
    /// idempotency key. It makes a create operation replayable (Phase 4).
    /// </summary>
    public const string IdempotencyRecordsCollection = "idempotencyRecords";

    /// <summary>
    /// Name of the collection holding the asset deletions that have not been completed
    /// yet. It makes a failed Cloudinary delete durable and therefore retryable
    /// (Phase 6).
    /// </summary>
    public const string PendingFileDeletionsCollection = "pendingFileDeletions";

    private readonly IMongoDatabase _database;

    public MongoDbContext(IMongoClient client, MongoDbOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        Client = client;
        _database = client.GetDatabase(options.DatabaseName);
        Database = _database;
    }

    public IMongoDatabase Database { get; }

    public IMongoClient Client { get; }

    public IMongoCollection<TDocument> GetCollection<TDocument>()
        => _database.GetCollection<TDocument>(CollectionName<TDocument>());

    /// <summary>
    /// Maps a document type to its collection name. Keeping the mapping in one place
    /// makes the collection names easy to audit and lets the migration tool reuse them.
    /// </summary>
    public static string CollectionName<TDocument>() => typeof(TDocument) switch
    {
        var t when t == typeof(Documents.UserDocument) => UsersCollection,
        var t when t == typeof(Documents.IdentityDocumentDocument) => IdentityDocumentsCollection,
        var t when t == typeof(Documents.OcrExtractionResultDocument) => OcrExtractionResultsCollection,
        var t when t == typeof(Auth.AccountDocument) => AccountsCollection,
        var t when t == typeof(Auth.RefreshTokenDocument) => RefreshTokensCollection,
        var t when t == typeof(Documents.AuditLogDocument) => AuditLogsCollection,
        var t when t == typeof(Documents.DeletedIdentityDocumentDocument) => DeletedIdentityDocumentsCollection,
        var t when t == typeof(Documents.IdempotencyRecordDocument) => IdempotencyRecordsCollection,
        var t when t == typeof(Documents.PendingFileDeletionDocument) => PendingFileDeletionsCollection,
        _ => throw new InvalidOperationException($"No MongoDB collection is mapped for {typeof(TDocument).Name}.")
    };
}
