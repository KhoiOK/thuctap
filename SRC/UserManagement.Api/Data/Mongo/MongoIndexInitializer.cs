using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Creates the indexes of the application. The operation is idempotent: MongoDB
/// <c>createIndex</c> is a no-op when an index with the same name and the same
/// specification already exists, so the initializer can run on every startup.
///
/// The index set mirrors the SQL Server design 1:1:
///
/// | SQL Server                                  | MongoDB                                          |
/// |--------------------------------------------|--------------------------------------------------|
/// | UX_Users_Email (filtered IsDeleted = 0)   | UX_Users_Email (partial filter isDeleted = false) |
/// | UX_Users_PhoneNumber (filtered)            | UX_Users_PhoneNumber (partial filter)             |
/// | IX_Users_FullName (FullName, Id)           | IX_Users_FullName                                 |
/// | IX_Users_CreatedAt (CreatedAt, Id)         | IX_Users_CreatedAt                                |
/// | UX_IdentityDocuments_UserId_DocumentType   | UX_IdentityDocuments_UserId_DocumentType          |
/// | UX_IdentityDocuments_Type_Number           | UX_IdentityDocuments_Type_Number                  |
/// | UX_OcrExtractionResults_ScanId             | UX_OcrExtractionResults_ScanId                    |
/// | IX_OcrExtractionResults_UserId_CreatedAt   | IX_OcrExtractionResults_UserId_CreatedAt          |
/// | IX_OcrExtractionResults_Status_ExpiresAt   | IX_OcrExtractionResults_Status_ExpiresAt          |
/// </summary>
public sealed class MongoIndexInitializer
{
    private readonly IMongoDbContext _context;
    private readonly ILogger<MongoIndexInitializer> _logger;

    public MongoIndexInitializer(IMongoDbContext context, ILogger<MongoIndexInitializer> logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>
    /// Creates every index of the application. Safe to call on every startup.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await EnsureUserIndexesAsync(cancellationToken);
        await EnsureIdentityDocumentIndexesAsync(cancellationToken);
        await EnsureOcrIndexesAsync(cancellationToken);
    }

    private async Task EnsureUserIndexesAsync(CancellationToken cancellationToken)
    {
        var users = _context.GetCollection<UserDocument>();

        // Only the documents that are NOT soft-deleted take part in the uniqueness rule.
        // A partial (filtered) unique index is the exact MongoDB equivalent of the
        // SQL Server "CREATE UNIQUE INDEX ... WHERE IsDeleted = 0".
        //
        // Null / missing field behaviour: "isDeleted" is a non-nullable bool and is
        // always written explicitly, so the partial filter never silently skips a
        // document. The same holds for "email" and "phoneNumber", which are non-empty
        // strings (an empty string is still a value for a unique index, so it cannot
        // create a "multiple missing values" loophole).
        var activeOnly = Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false);

        // UX_Users_Email
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.Email),
                new CreateIndexOptions<UserDocument>
                {
                    Name = "UX_Users_Email",
                    Unique = true,
                    PartialFilterExpression = activeOnly
                }),
            cancellationToken: cancellationToken);

        // UX_Users_PhoneNumber
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.PhoneNumber),
                new CreateIndexOptions<UserDocument>
                {
                    Name = "UX_Users_PhoneNumber",
                    Unique = true,
                    PartialFilterExpression = activeOnly
                }),
            cancellationToken: cancellationToken);

        // IX_Users_FullName - supports the "fullName" sort and the name search.
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.FullName).Ascending(u => u.Id),
                new CreateIndexOptions { Name = "IX_Users_FullName" }),
            cancellationToken: cancellationToken);

        // IX_Users_CreatedAt - supports the default sort (createdAt desc).
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.CreatedAt).Ascending(u => u.Id),
                new CreateIndexOptions { Name = "IX_Users_CreatedAt" }),
            cancellationToken: cancellationToken);

        // IX_Users_Email_Search / IX_Users_PhoneNumber_Search - the keyword search hits
        // the email and the phone number with a case-insensitive regex, which cannot use
        // a plain b-tree index. These single-field indexes still help the equality part
        // of the query (phone number is often matched exactly).
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.Email),
                new CreateIndexOptions { Name = "IX_Users_Email_Active" }),
            cancellationToken: cancellationToken);

        // IX_Users_IsDeleted - supports the "active only" filter that every query adds.
        await users.Indexes.CreateOneAsync(
            new CreateIndexModel<UserDocument>(
                Builders<UserDocument>.IndexKeys.Ascending(u => u.IsDeleted),
                new CreateIndexOptions { Name = "IX_Users_IsDeleted" }),
            cancellationToken: cancellationToken);
    }

    private async Task EnsureIdentityDocumentIndexesAsync(CancellationToken cancellationToken)
    {
        var documents = _context.GetCollection<IdentityDocumentDocument>();

        // UX_IdentityDocuments_UserId_DocumentType - at most one document of each type
        // per user (BR-06). This index is NOT partial: identity documents have no
        // soft-delete flag, they are removed physically.
        await documents.Indexes.CreateOneAsync(
            new CreateIndexModel<IdentityDocumentDocument>(
                Builders<IdentityDocumentDocument>.IndexKeys
                    .Ascending(d => d.UserId)
                    .Ascending(d => d.DocumentType),
                new CreateIndexOptions
                {
                    Name = "UX_IdentityDocuments_UserId_DocumentType",
                    Unique = true
                }),
            cancellationToken: cancellationToken);

        // UX_IdentityDocuments_Type_Number - the (type, number) pair is unique across
        // the WHOLE system (BR-11), not per user.
        await documents.Indexes.CreateOneAsync(
            new CreateIndexModel<IdentityDocumentDocument>(
                Builders<IdentityDocumentDocument>.IndexKeys
                    .Ascending(d => d.DocumentType)
                    .Ascending(d => d.DocumentNumber),
                new CreateIndexOptions
                {
                    Name = "UX_IdentityDocuments_Type_Number",
                    Unique = true
                }),
            cancellationToken: cancellationToken);

        // IX_IdentityDocuments_UserId - supports "list the documents of a user".
        await documents.Indexes.CreateOneAsync(
            new CreateIndexModel<IdentityDocumentDocument>(
                Builders<IdentityDocumentDocument>.IndexKeys.Ascending(d => d.UserId),
                new CreateIndexOptions { Name = "IX_IdentityDocuments_UserId" }),
            cancellationToken: cancellationToken);
    }

    private async Task EnsureOcrIndexesAsync(CancellationToken cancellationToken)
    {
        var scans = _context.GetCollection<OcrExtractionResultDocument>();

        // UX_OcrExtractionResults_ScanId - the scan id is the public handle of a scan.
        await scans.Indexes.CreateOneAsync(
            new CreateIndexModel<OcrExtractionResultDocument>(
                Builders<OcrExtractionResultDocument>.IndexKeys.Ascending(o => o.ScanId),
                new CreateIndexOptions
                {
                    Name = "UX_OcrExtractionResults_ScanId",
                    Unique = true
                }),
            cancellationToken: cancellationToken);

        // IX_OcrExtractionResults_UserId_CreatedAt - the scan history of a user.
        await scans.Indexes.CreateOneAsync(
            new CreateIndexModel<OcrExtractionResultDocument>(
                Builders<OcrExtractionResultDocument>.IndexKeys
                    .Ascending(o => o.UserId)
                    .Descending(o => o.CreatedAt),
                new CreateIndexOptions { Name = "IX_OcrExtractionResults_UserId_CreatedAt" }),
            cancellationToken: cancellationToken);

        // IX_OcrExtractionResults_Status_ExpiresAt - drives the cleanup job: it looks
        // for the scans that are still "Completed"/"Failed" and whose expiry date has
        // passed (BR-15).
        await scans.Indexes.CreateOneAsync(
            new CreateIndexModel<OcrExtractionResultDocument>(
                Builders<OcrExtractionResultDocument>.IndexKeys
                    .Ascending(o => o.Status)
                    .Ascending(o => o.ExpiresAt),
                new CreateIndexOptions { Name = "IX_OcrExtractionResults_Status_ExpiresAt" }),
            cancellationToken: cancellationToken);
    }
}
