using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// Data-access contract for the <c>pendingFileDeletions</c> collection - the durable
/// queue of the asset deletions that have not been completed yet (Phase 6).
/// </summary>
public interface IPendingFileDeletionRepository
{
    /// <summary>
    /// Enqueues a deletion. The operation is idempotent: enqueuing the same public id
    /// twice updates the existing record instead of creating a second one.
    /// </summary>
    Task EnqueueAsync(
        string publicId,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the records that are still pending, oldest first, limited to
    /// <paramref name="limit"/> records.
    /// </summary>
    Task<IReadOnlyList<PendingFileDeletionDocument>> ListPendingAsync(
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns EVERY record of the queue - the pending ones AND the abandoned ones.
    /// Used by the reconciliation report, which must list the abandoned records as
    /// permanent orphans.
    /// </summary>
    Task<IReadOnlyList<PendingFileDeletionDocument>> ListAllAsync(
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a deletion as completed and removes the record from the queue.
    /// </summary>
    Task CompleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the queue entry of an asset, whichever record holds it. Used when the
    /// deletion is confirmed by the public id instead of by the record id.
    /// </summary>
    Task<long> CompleteByPublicIdAsync(string publicId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a failed attempt: the attempt counter goes up, the last error is
    /// stored and the record stays in the queue for the next run.
    /// </summary>
    Task RecordFailureAsync(
        Guid id,
        string error,
        DateTime attemptedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks a deletion as abandoned after too many failed attempts. The record stays
    /// in the collection so the reconciliation report can still list the asset.
    /// </summary>
    Task AbandonAsync(Guid id, DateTime abandonedAtUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the records that are still waiting for a retry. Used by the health
    /// endpoint and by the reconciliation report.
    /// </summary>
    Task<long> CountPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the records that were abandoned - the deletions that never succeeded.
    /// </summary>
    Task<long> CountAbandonedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// MongoDB implementation of <see cref="IPendingFileDeletionRepository"/>.
/// </summary>
public sealed class PendingFileDeletionRepository : IPendingFileDeletionRepository
{
    private readonly IMongoCollection<PendingFileDeletionDocument> _pending;
    private readonly TimeProvider _time;

    public PendingFileDeletionRepository(IMongoDbContext context, TimeProvider time)
    {
        _pending = context.GetCollection<PendingFileDeletionDocument>();
        _time = time;
    }

    public async Task EnqueueAsync(
        string publicId,
        string reason,
        Guid? ownerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(publicId))
        {
            return;
        }

        var trimmed = publicId.Trim();
        var now = _time.GetUtcNow().UtcDateTime;

        // The unique index on PublicIdKey makes the queue idempotent. The upsert
        // re-arms a record that was previously completed: an asset that was deleted
        // and then somehow re-created must be deletable again.
        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.PublicIdKey, trimmed);

        var update = Builders<PendingFileDeletionDocument>.Update
            .SetOnInsert(p => p.Id, Guid.NewGuid())
            .SetOnInsert(p => p.CreatedAt, now)
            .SetOnInsert(p => p.AttemptCount, 0)
            .Set(p => p.PublicId, trimmed)
            .Set(p => p.Reason, reason)
            .Set(p => p.OwnerId, ownerId)
            .Set(p => p.AbandonedAt, null)
            .Set(p => p.LastError, null);

        await _pending.UpdateOneAsync(
            filter,
            update,
            new UpdateOptions { IsUpsert = true },
            cancellationToken);
    }

    public async Task<IReadOnlyList<PendingFileDeletionDocument>> ListPendingAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            limit = 100;
        }

        // The records that were abandoned are excluded: they are reported, not retried.
        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.AbandonedAt, null);

        return await _pending
            .Find(filter)
            .Sort(Builders<PendingFileDeletionDocument>.Sort.Ascending(p => p.CreatedAt))
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingFileDeletionDocument>> ListAllAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            limit = 100;
        }

        return await _pending
            .Find(Builders<PendingFileDeletionDocument>.Filter.Empty)
            .Sort(Builders<PendingFileDeletionDocument>.Sort.Ascending(p => p.CreatedAt))
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task CompleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.Id, id);
        await _pending.DeleteOneAsync(filter, cancellationToken);
    }

    public async Task<long> CompleteByPublicIdAsync(string publicId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(publicId))
        {
            return 0;
        }

        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.PublicIdKey, publicId.Trim());
        var result = await _pending.DeleteManyAsync(filter, cancellationToken);
        return result.DeletedCount;
    }

    public async Task RecordFailureAsync(
        Guid id,
        string error,
        DateTime attemptedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.Id, id);

        var update = Builders<PendingFileDeletionDocument>.Update
            .Inc(p => p.AttemptCount, 1)
            .Set(p => p.LastAttemptAt, attemptedAtUtc)
            .Set(p => p.LastError, error);

        await _pending.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task AbandonAsync(Guid id, DateTime abandonedAtUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.Id, id);

        var update = Builders<PendingFileDeletionDocument>.Update
            .Set(p => p.AbandonedAt, abandonedAtUtc);

        await _pending.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task<long> CountPendingAsync(CancellationToken cancellationToken = default)
        => await _pending.CountDocumentsAsync(
            Builders<PendingFileDeletionDocument>.Filter.Eq(p => p.AbandonedAt, null),
            cancellationToken: cancellationToken);

    public async Task<long> CountAbandonedAsync(CancellationToken cancellationToken = default)
        => await _pending.CountDocumentsAsync(
            Builders<PendingFileDeletionDocument>.Filter.Ne(p => p.AbandonedAt, null),
            cancellationToken: cancellationToken);
}
