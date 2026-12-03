using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// MongoDB implementation of <see cref="IIdentityDocumentRepository"/>.
/// </summary>
public sealed class IdentityDocumentRepository : IIdentityDocumentRepository
{
    private readonly IMongoCollection<IdentityDocumentDocument> _documents;

    public IdentityDocumentRepository(IMongoDbContext context)
    {
        _documents = context.GetCollection<IdentityDocumentDocument>();
    }

    public async Task<IReadOnlyList<IdentityDocument>> ListByUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var documents = await _documents
            .Find(Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId))
            .Sort(Builders<IdentityDocumentDocument>.Sort.Ascending(d => d.DocumentType))
            .ToListAsync(cancellationToken);

        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task<IdentityDocument?> GetByIdAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.Id, documentId)
                     & Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId);

        var document = await _documents.Find(filter).FirstOrDefaultAsync(cancellationToken);
        return document?.ToEntity();
    }

    public async Task<bool> ExistsForTypeAsync(Guid userId, DocumentType documentType, Guid? excludeDocumentId = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId)
                     & Builders<IdentityDocumentDocument>.Filter.Eq(d => d.DocumentType, (int)documentType);

        if (excludeDocumentId is not null)
        {
            filter &= Builders<IdentityDocumentDocument>.Filter.Ne(d => d.Id, excludeDocumentId.Value);
        }

        return await _documents.Find(filter).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task<bool> ExistsForNumberAsync(DocumentType documentType, string documentNumber, Guid? excludeDocumentId = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.DocumentType, (int)documentType)
                     & Builders<IdentityDocumentDocument>.Filter.Eq(d => d.DocumentNumber, documentNumber);

        if (excludeDocumentId is not null)
        {
            filter &= Builders<IdentityDocumentDocument>.Filter.Ne(d => d.Id, excludeDocumentId.Value);
        }

        return await _documents.Find(filter).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task InsertAsync(IdentityDocument document, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var doc = document.ToDocument();
        if (session is not null)
        {
            await _documents.InsertOneAsync(session, doc, cancellationToken: cancellationToken);
            return;
        }

        await _documents.InsertOneAsync(doc, cancellationToken: cancellationToken);
    }

    public async Task UpdateAsync(IdentityDocument document, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.Id, document.Id)
                     & Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, document.UserId);

        var update = Builders<IdentityDocumentDocument>.Update
            .Set(d => d.DocumentNumber, document.DocumentNumber)
            .Set(d => d.IssuedDate, MongoMappings.ToDateOnlyString(document.IssuedDate))
            .Set(d => d.ExpiryDate, MongoMappings.ToDateOnlyString(document.ExpiryDate))
            .Set(d => d.FrontImagePublicId, document.FrontImagePublicId)
            .Set(d => d.BackImagePublicId, document.BackImagePublicId)
            .Set(d => d.FrontImageVersion, document.FrontImageVersion)
            .Set(d => d.BackImageVersion, document.BackImageVersion)
            .Set(d => d.FrontImageWidth, document.FrontImageWidth)
            .Set(d => d.FrontImageHeight, document.FrontImageHeight)
            .Set(d => d.BackImageWidth, document.BackImageWidth)
            .Set(d => d.BackImageHeight, document.BackImageHeight)
            .Set(d => d.UpdatedAt, document.UpdatedAt is null ? null : MongoMappings.ToUtc(document.UpdatedAt.Value));

        var result = session is not null
            ? await _documents.UpdateOneAsync(session, filter, update, cancellationToken: cancellationToken)
            : await _documents.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);

        if (result.MatchedCount == 0)
        {
            throw new MongoDocumentNotFoundException(document.Id);
        }
    }

    public async Task<bool> DeleteAsync(Guid documentId, Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.Id, documentId)
                     & Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId);

        var result = session is not null
            ? await _documents.DeleteOneAsync(session, filter, new DeleteOptions(), cancellationToken)
            : await _documents.DeleteOneAsync(filter, cancellationToken);

        return result.DeletedCount > 0;
    }

    public async Task DeleteByUserAsync(Guid userId, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId);

        if (session is not null)
        {
            await _documents.DeleteManyAsync(session, filter, new DeleteOptions(), cancellationToken);
            return;
        }

        await _documents.DeleteManyAsync(filter, cancellationToken);
    }

    public async Task<long> CountByUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await _documents.CountDocumentsAsync(
            Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId),
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<IdentityDocument>> ListLiveForReconciliationAsync(
        int page = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize is <= 0 or > 500) pageSize = 100;

        // The documents of the users that were NOT soft-deleted. A soft-deleted user
        // has no live record, so its assets are orphans by definition and must not
        // mask the real orphans.
        var liveUserIds = await _documents.Database
            .GetCollection<UserDocument>(MongoDbContext.CollectionName<UserDocument>())
            .Find(Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false))
            .Project(u => u.Id)
            .ToListAsync(cancellationToken);

        if (liveUserIds.Count == 0)
        {
            return Array.Empty<IdentityDocument>();
        }

        var filter = Builders<IdentityDocumentDocument>.Filter.In(
            d => d.UserId,
            liveUserIds);

        var documents = await _documents
            .Find(filter)
            .Sort(Builders<IdentityDocumentDocument>.Sort.Ascending(d => d.CreatedAt))
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(cancellationToken);

        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task<IReadOnlyDictionary<Guid, long>> CountByUsersAsync(
        IReadOnlyCollection<Guid> userIds,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, long>();
        if (userIds.Count == 0)
        {
            return result;
        }

        // One aggregation instead of one query per user: group the documents by their
        // owner. This is the MongoDB equivalent of the EF Core JOIN + GROUP BY that
        // produced the "documentCount" column of the user list.
        //
        // The aggregation runs on the raw collection because the typed LINQ API of the
        // driver does not expose a "group by" with a stable shape across the 3.x line.
        // The result set is tiny (one row per user of the page).
        var definition = PipelineDefinition<BsonDocument, BsonDocument>.Create(
            new BsonDocument[]
            {
                new("$match", new BsonDocument
                {
                    { "userId", new BsonDocument("$in", new BsonArray(userIds.Select(id => (BsonValue)id.ToString("D")))) }
                }),
                new("$group", new BsonDocument
                {
                    { "_id", "$userId" },
                    { "count", new BsonDocument("$sum", 1) }
                })
            });
        var cursor = await _documents.Database.GetCollection<BsonDocument>(
            MongoDbContext.CollectionName<IdentityDocumentDocument>())
            .AggregateAsync(definition, cancellationToken: cancellationToken);

        var documents = await cursor.ToListAsync(cancellationToken);
        foreach (var document in documents)
        {
            if (document.TryGetValue("_id", out var idValue) && idValue.IsString)
            {
                if (Guid.TryParse(idValue.AsString, out var userId))
                {
                    result[userId] = document.TryGetValue("count", out var countValue) ? countValue.ToInt64() : 0;
                }
            }
        }

        return result;
    }
}

/// <summary>
/// Thrown when an update targets an identity document that no longer exists.
/// </summary>
public sealed class MongoDocumentNotFoundException : Exception
{
    public MongoDocumentNotFoundException(Guid documentId)
        : base($"Identity document {documentId} does not exist any more.")
    {
        DocumentId = documentId;
    }

    public Guid DocumentId { get; }
}