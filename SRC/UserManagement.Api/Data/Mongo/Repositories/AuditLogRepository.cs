using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// Writes the durable audit trail (Phase 2).
///
/// <para>
/// The audit log is <b>append-only</b> and it is written on a <b>best-effort</b> basis:
/// a failure to write the audit entry must never fail the business operation that it
/// documents. The reason is the opposite of what one would expect: the business write
/// is the one the user asked for, the audit entry is a by-product. Losing an audit
/// entry is bad but recoverable (the application log still has the line), while
/// rolling back a successful deletion because the audit write failed would be worse.
/// The failure is logged at <c>Error</c> level so that it reaches the monitoring.
/// </para>
///
/// <para>
/// The entries never contain personal data - see <see cref="AuditLogDocument"/>.
/// </para>
/// </summary>
public interface IAuditLogRepository
{
    /// <summary>
    /// Appends one entry to the audit trail. Never throws.
    /// </summary>
    Task WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends several entries in one round-trip. Never throws.
    /// </summary>
    Task WriteManyAsync(IReadOnlyCollection<AuditLogEntry> entries, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the trail of one entity, newest first. Used by the admin UI and by the tests.
    /// </summary>
    Task<IReadOnlyList<AuditLogDocument>> ListForEntityAsync(
        string entityType,
        Guid entityId,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the trail of one actor, newest first. Used to answer "what did this admin do?".
    /// </summary>
    Task<IReadOnlyList<AuditLogDocument>> ListForActorAsync(
        Guid actorId,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the audit entries that are older than the given instant (F-07).
    ///
    /// <para>
    /// The trail is kept for years - it is the evidence of what the system did - but
    /// "for years" is not "for ever". The retention period is configurable, and the
    /// entries that outlived it are removed.
    /// </para>
    /// </summary>
    /// <returns>The number of entries that were removed.</returns>
    Task<long> PurgeOlderThanAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the audit entries that are older than the given instant (F-07).
    /// It is what the dry-run reports.
    /// </summary>
    Task<long> CountOlderThanAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default);
}

/// <summary>
/// The payload of an audit entry. It is a plain object so that the callers do not have
/// to know about the MongoDB document type.
/// </summary>
public sealed class AuditLogEntry
{
    /// <summary>The operation: "Create", "Update", "Delete", "Restore".</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>The kind of the affected entity: "User", "IdentityDocument".</summary>
    public string EntityType { get; init; } = string.Empty;

    /// <summary>The id of the affected entity.</summary>
    public Guid EntityId { get; init; }

    /// <summary>Who performed the operation. Null for the system itself.</summary>
    public Guid? ActorId { get; init; }

    /// <summary>The role of the actor ("Admin", "User", "System").</summary>
    public string? ActorRole { get; init; }

    /// <summary>
    /// The names of the fields that changed - NEVER their values, because the values
    /// would carry the personal data into a log that is meant to be kept forever.
    /// </summary>
    public IReadOnlyCollection<string> ChangedFields { get; init; } = Array.Empty<string>();

    /// <summary>The UTC instant of the operation.</summary>
    public DateTime OccurredAt { get; init; } = DateTime.UtcNow;

    /// <summary>A short technical detail. Must not contain personal data.</summary>
    public string? Detail { get; init; }

    /// <summary>The correlation id of the request.</summary>
    public string? CorrelationId { get; init; }
}

/// <summary>
/// MongoDB implementation of <see cref="IAuditLogRepository"/>.
/// </summary>
public sealed class AuditLogRepository : IAuditLogRepository
{
    private readonly IMongoCollection<AuditLogDocument> _auditLogs;
    private readonly ILogger<AuditLogRepository> _logger;

    public AuditLogRepository(IMongoDbContext context, ILogger<AuditLogRepository> logger)
    {
        _auditLogs = context.GetCollection<AuditLogDocument>();
        _logger = logger;
    }

    public async Task WriteAsync(AuditLogEntry entry, CancellationToken cancellationToken = default)
    {
        try
        {
            await _auditLogs.InsertOneAsync(ToDocument(entry), cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "The audit entry {Action} on {EntityType} {EntityId} could not be written.",
                entry.Action, entry.EntityType, entry.EntityId);
        }
    }

    public async Task WriteManyAsync(IReadOnlyCollection<AuditLogEntry> entries, CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return;
        }

        try
        {
            var documents = entries.Select(ToDocument).ToList();
            await _auditLogs.InsertManyAsync(documents, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Count} audit entries could not be written.", entries.Count);
        }
    }

    public async Task<IReadOnlyList<AuditLogDocument>> ListForEntityAsync(
        string entityType,
        Guid entityId,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<AuditLogDocument>.Filter.Eq(a => a.EntityType, entityType)
                     & Builders<AuditLogDocument>.Filter.Eq(a => a.EntityId, entityId);

        return await _auditLogs
            .Find(filter)
            .Sort(Builders<AuditLogDocument>.Sort.Descending(a => a.OccurredAt))
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditLogDocument>> ListForActorAsync(
        Guid actorId,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<AuditLogDocument>.Filter.Eq(a => a.ActorId, actorId);

        return await _auditLogs
            .Find(filter)
            .Sort(Builders<AuditLogDocument>.Sort.Descending(a => a.OccurredAt))
            .Limit(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<long> PurgeOlderThanAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<AuditLogDocument>.Filter.Lt(
            a => a.OccurredAt, MongoMappings.ToUtc(olderThanUtc));

        var result = await _auditLogs.DeleteManyAsync(filter, cancellationToken);

        return result.DeletedCount;
    }

    public async Task<long> CountOlderThanAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<AuditLogDocument>.Filter.Lt(
            a => a.OccurredAt, MongoMappings.ToUtc(olderThanUtc));

        return await _auditLogs.CountDocumentsAsync(filter, cancellationToken: cancellationToken);
    }

    private static AuditLogDocument ToDocument(AuditLogEntry entry) => new()
    {
        Id = Guid.NewGuid(),
        Action = entry.Action,
        EntityType = entry.EntityType,
        EntityId = entry.EntityId,
        ActorId = entry.ActorId,
        ActorRole = entry.ActorRole,
        ChangedFields = entry.ChangedFields.ToList(),
        OccurredAt = entry.OccurredAt,
        Detail = entry.Detail,
        CorrelationId = entry.CorrelationId
    };
}
