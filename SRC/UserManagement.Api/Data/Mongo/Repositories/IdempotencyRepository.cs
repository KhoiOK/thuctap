using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// The stored answer of a request that was already processed.
/// </summary>
/// <param name="Found">True when a record for the key exists.</param>
/// <param name="StatusCode">The status code of the original answer.</param>
/// <param name="ResourceId">The identifier of the created record, when there is one.</param>
public sealed record IdempotencyResult(bool Found, int StatusCode, string? ResourceId);

/// <summary>
/// Stores the answers of the requests that carried an idempotency key.
/// </summary>
public interface IIdempotencyRepository
{
    /// <summary>
    /// Returns the stored answer of the key, or a result with
    /// <c>Found = false</c> when the key was never used.
    /// </summary>
    Task<IdempotencyResult> TryGetAsync(string scope, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the answer of the key.
    /// </summary>
    /// <remarks>
    /// The insert is atomic on the unique index of the scope: when two requests
    /// with the same key arrive at the same time, exactly one of them wins and
    /// the other one gets a duplicate key error - which is the signal that it
    /// must replay the winner's answer instead of creating a second record.
    /// </remarks>
    Task<bool> TryStoreAsync(
        string scope,
        string actorId,
        string operation,
        int statusCode,
        string? resourceId,
        TimeSpan ttl,
        CancellationToken cancellationToken);
}

/// <summary>
/// The MongoDB implementation of <see cref="IIdempotencyRepository"/>.
/// </summary>
public sealed class IdempotencyRepository : IIdempotencyRepository
{
    private readonly IMongoCollection<IdempotencyRecordDocument> _collection;

    public IdempotencyRepository(IMongoDbContext context)
    {
        _collection = context.GetCollection<IdempotencyRecordDocument>();
    }

    public async Task<IdempotencyResult> TryGetAsync(string scope, CancellationToken cancellationToken)
    {
        var record = await _collection
            .Find(x => x.Scope == scope)
            .FirstOrDefaultAsync(cancellationToken);

        return record is null
            ? new IdempotencyResult(false, StatusCodes.Status200OK, null)
            : new IdempotencyResult(true, record.StatusCode, record.ResourceId);
    }

    public async Task<bool> TryStoreAsync(
        string scope,
        string actorId,
        string operation,
        int statusCode,
        string? resourceId,
        TimeSpan ttl,
        CancellationToken cancellationToken)
    {
        var record = new IdempotencyRecordDocument
        {
            Scope = scope,
            ActorId = actorId,
            Operation = operation,
            StatusCode = statusCode,
            ResourceId = resourceId,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(ttl)
        };

        try
        {
            await _collection.InsertOneAsync(record, cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // The key is already in use: another request with the same key won
            // the race. The caller replays the stored answer instead of
            // performing the operation a second time.
            return false;
        }
    }
}
