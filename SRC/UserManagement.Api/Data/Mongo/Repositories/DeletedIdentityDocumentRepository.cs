using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// The quarantine of the identity documents of a soft-deleted user (Phase 2).
///
/// <para>
/// The dependents of a user are MOVED here instead of being deleted, so that a failed
/// soft-delete can be undone. The move happens after the user has been marked as
/// deleted, so the related data is never destroyed while the user is still active.
/// </para>
/// </summary>
public interface IDeletedIdentityDocumentRepository
{
    /// <summary>
    /// Moves the documents of a user into the quarantine and returns them, so that the
    /// caller can restore them if a later step fails.
    /// </summary>
    Task<IReadOnlyList<IdentityDocument>> QuarantineByUserAsync(
        Guid userId,
        DateTime deletedAtUtc,
        string reason,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts the quarantined documents of a user back into the live collection.
    /// Returns the number of restored documents.
    /// </summary>
    Task<int> RestoreByUserAsync(
        Guid userId,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The number of documents that are currently quarantined for a user.
    /// </summary>
    Task<long> CountByUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// MongoDB implementation of <see cref="IDeletedIdentityDocumentRepository"/>.
/// </summary>
public sealed class DeletedIdentityDocumentRepository : IDeletedIdentityDocumentRepository
{
    private readonly IMongoDbContext _context;
    private readonly IMongoCollection<DeletedIdentityDocumentDocument> _quarantine;
    private readonly ILogger<DeletedIdentityDocumentRepository> _logger;

    public DeletedIdentityDocumentRepository(
        IMongoDbContext context,
        ILogger<DeletedIdentityDocumentRepository> logger)
    {
        _context = context;
        _quarantine = context.GetCollection<DeletedIdentityDocumentDocument>();
        _logger = logger;
    }

    public async Task<IReadOnlyList<IdentityDocument>> QuarantineByUserAsync(
        Guid userId,
        DateTime deletedAtUtc,
        string reason,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default)
    {
        var live = _context.GetCollection<IdentityDocumentDocument>();
        var filter = Builders<IdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId);

        // 1. Read the documents that will be moved. They are returned so that the
        //    caller can undo the move when a later step of the soft-delete fails.
        var documents = await live.Find(filter).ToListAsync(cancellationToken);
        if (documents.Count == 0)
        {
            return Array.Empty<IdentityDocument>();
        }

        // 2. Copy them into the quarantine. The BSON serializer of the document type
        //    is used so that the copy is byte-identical to the original - a restore is
        //    then a plain insert.
        var copies = documents.Select(d => new DeletedIdentityDocumentDocument
        {
            Id = d.Id,
            OriginalCollection = MongoDbContext.IdentityDocumentsCollection,
            Original = d.ToRawBson(),
            UserId = d.UserId,
            DeletedAt = deletedAtUtc,
            Reason = reason
        }).ToList();

        if (session is not null)
        {
            await _quarantine.InsertManyAsync(session, copies, cancellationToken: cancellationToken);
        }
        else
        {
            await _quarantine.InsertManyAsync(copies, cancellationToken: cancellationToken);
        }

        // 3. Remove them from the live collection. Only now are they really gone from
        //    the active data set - and they still exist in the quarantine.
        if (session is not null)
        {
            await live.DeleteManyAsync(session, filter, new DeleteOptions(), cancellationToken);
        }
        else
        {
            await live.DeleteManyAsync(filter, cancellationToken);
        }

        _logger.LogInformation(
            "{Count} identity document(s) of user {UserId} were moved to the quarantine.",
            documents.Count, userId);

        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task<int> RestoreByUserAsync(
        Guid userId,
        IClientSessionHandle? session = null,
        CancellationToken cancellationToken = default)
    {
        var quarantineFilter = Builders<DeletedIdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId);
        var quarantined = await _quarantine.Find(quarantineFilter).ToListAsync(cancellationToken);
        if (quarantined.Count == 0)
        {
            return 0;
        }

        var live = _context.GetCollection<IdentityDocumentDocument>();
        var restored = new List<IdentityDocumentDocument>(quarantined.Count);

        foreach (var entry in quarantined)
        {
            var document = BsonSerializer.Deserialize<IdentityDocumentDocument>(entry.Original);
            restored.Add(document);
        }

        if (session is not null)
        {
            await live.InsertManyAsync(session, restored, cancellationToken: cancellationToken);
            await _quarantine.DeleteManyAsync(session, quarantineFilter, new DeleteOptions(), cancellationToken);
        }
        else
        {
            await live.InsertManyAsync(restored, cancellationToken: cancellationToken);
            await _quarantine.DeleteManyAsync(quarantineFilter, cancellationToken);
        }

        _logger.LogInformation(
            "{Count} identity document(s) of user {UserId} were restored from the quarantine.",
            restored.Count, userId);

        return restored.Count;
    }

    public async Task<long> CountByUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await _quarantine.CountDocumentsAsync(
            Builders<DeletedIdentityDocumentDocument>.Filter.Eq(d => d.UserId, userId),
            cancellationToken: cancellationToken);
}
