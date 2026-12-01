using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Documents;

namespace SqlToMongoMigrator;

/// <summary>
/// Writes the documents to the target MongoDB database.
///
/// Every write is an UPSERT keyed by the "_id" (the GUID of the SQL Server row), so
/// the migration is IDEMPOTENT: re-running it updates the documents that changed and
/// leaves the others alone.
/// </summary>
internal sealed class MongoTargetWriter : IDisposable
{
    private readonly IMongoClient _client;
    private readonly IMongoDatabase _database;
    private readonly MigratorOptions _options;

    public MongoTargetWriter(MigratorOptions options)
    {
        _options = options;

        var settings = MongoClientSettings.FromConnectionString(options.MongoConnectionString);
        settings.ServerSelectionTimeout = TimeSpan.FromSeconds(30);
        settings.ConnectTimeout = TimeSpan.FromSeconds(15);
        settings.RetryWrites = true;

        _client = new MongoClient(settings);
        _database = _client.GetDatabase(options.TargetDatabase);
    }

    /// <summary>Returns the typed collection of the given document type.</summary>
    public IMongoCollection<TDocument> Collection<TDocument>()
        => _database.GetCollection<TDocument>(CollectionName<TDocument>());

    private static string CollectionName<TDocument>() => typeof(TDocument) switch
    {
        var t when t == typeof(UserDocument) => MongoDbContext.UsersCollection,
        var t when t == typeof(IdentityDocumentDocument) => MongoDbContext.IdentityDocumentsCollection,
        var t when t == typeof(OcrExtractionResultDocument) => MongoDbContext.OcrExtractionResultsCollection,
        _ => throw new InvalidOperationException($"No MongoDB collection is mapped for {typeof(TDocument).Name}.")
    };

    /// <summary>Drops the three collections of the application (DANGEROUS).</summary>
    public async Task DropAsync(CancellationToken cancellationToken)
    {
        await _database.DropCollectionAsync(MongoDbContext.UsersCollection, cancellationToken);
        await _database.DropCollectionAsync(MongoDbContext.IdentityDocumentsCollection, cancellationToken);
        await _database.DropCollectionAsync(MongoDbContext.OcrExtractionResultsCollection, cancellationToken);
    }

    /// <summary>
    /// Upserts a batch of documents. Returns the number of documents that were
    /// inserted, updated and left untouched.
    ///
    /// When <see cref="MigratorOptions.Overwrite"/> is false, the documents that already
    /// exist in the target are kept: the write is skipped instead of replacing them.
    /// </summary>
    public async Task<(long Inserted, long Modified, long Unchanged)> WriteAsync<TDocument>(
        IReadOnlyList<TDocument> documents,
        CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return (0, 0, 0);
        }

        var collection = Collection<TDocument>();

        if (!_options.Overwrite)
        {
            return await WriteWithoutOverwriteAsync(collection, documents, cancellationToken);
        }

        var models = new List<WriteModel<TDocument>>(documents.Count);

        foreach (var document in documents)
        {
            models.Add(new ReplaceOneModel<TDocument>(
                Builders<TDocument>.Filter.Eq("_id", IdStringOf(document)),
                document)
            {
                IsUpsert = true
            });
        }

        var result = await collection.BulkWriteAsync(models, new BulkWriteOptions
        {
            IsOrdered = false
        }, cancellationToken);

        return (result.InsertedCount, result.ModifiedCount, result.MatchedCount - result.ModifiedCount);
    }

    /// <summary>
    /// Inserts the documents that do not exist yet and leaves the existing ones
    /// untouched.
    /// </summary>
    private async Task<(long Inserted, long Modified, long Unchanged)> WriteWithoutOverwriteAsync<TDocument>(
        IMongoCollection<TDocument> collection,
        IReadOnlyList<TDocument> documents,
        CancellationToken cancellationToken)
    {
        var ids = documents.Select(d => IdStringOf(d)).ToList();

        var existing = await collection
            .Find(Builders<TDocument>.Filter.In("_id", ids))
            .ToListAsync(cancellationToken);

        var existingIds = existing
            .Select(IdStringOf)
            .ToHashSet(StringComparer.Ordinal);

        var toInsert = documents.Where(d => !existingIds.Contains(IdStringOf(d))).ToList();

        if (toInsert.Count > 0)
        {
            await collection.InsertManyAsync(toInsert, new InsertManyOptions
            {
                IsOrdered = false
            }, cancellationToken);
        }

        return (toInsert.Count, 0, documents.Count - toInsert.Count);
    }

    /// <summary>Extracts the "_id" of a document (the GUID of the SQL Server row).</summary>
    private static Guid IdOf<TDocument>(TDocument document)
    {
        var property = typeof(TDocument).GetProperty("Id");
        if (property is null || property.PropertyType != typeof(Guid))
        {
            throw new InvalidOperationException($"{typeof(TDocument).Name} has no Guid 'Id' property.");
        }

        return (Guid)property.GetValue(document)!;
    }

    /// <summary>
    /// Extracts the "_id" of a document as the canonical string form of the GUID. The
    /// documents store their id as a BSON string (see the <c>[BsonRepresentation]</c>
    /// attribute of the document classes), so the filters must use the same form - a
    /// raw <see cref="Guid"/> would be serialized with the "Unspecified" representation
    /// and would never match.
    /// </summary>
    private static string IdStringOf<TDocument>(TDocument document)
        => IdOf(document).ToString("D");

    /// <summary>Counts the documents of the given collection.</summary>
    public Task<long> CountAsync<TDocument>(CancellationToken cancellationToken)
        => Collection<TDocument>().CountDocumentsAsync(FilterDefinition<TDocument>.Empty, cancellationToken: cancellationToken);

    /// <summary>
    /// Creates the indexes of the application in the target database. The operation is
    /// idempotent, exactly like the one the API performs on startup.
    /// </summary>
    public async Task EnsureIndexesAsync(CancellationToken cancellationToken)
    {
        var initializer = new MongoIndexInitializer(
            new MongoDbContext(_client, new MongoDbOptions { DatabaseName = _options.TargetDatabase }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MongoIndexInitializer>.Instance);

        await initializer.InitializeAsync(cancellationToken);
    }

    public void Dispose() => _client.Dispose();
}
