using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// MongoDB document for the <c>auditLogs</c> collection - the durable trail of every
/// write operation on the business data (Phase 2).
///
/// <para>
/// <b>What is recorded.</b> WHO did WHAT to WHICH record, and WHEN. That is enough to
/// answer "who deleted this person?" months later.
/// </para>
///
/// <para>
/// <b>What is NOT recorded.</b> The identity document number, the full name, the date of
/// birth, the address and the image ids. The audit trail is not a second copy of the
/// personal data: it is a log that can be kept forever, exported to a SIEM and read by
/// an administrator, so it must not contain the CCCD details (the specification
/// explicitly forbids it). The affected record is identified by its id only.
/// </para>
///
/// <para>
/// The document is append-only. There is no update and no delete path.
/// </para>
/// </summary>
[BsonIgnoreExtraElements]
public sealed class AuditLogDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    /// <summary>The operation: Create / Update / Delete / Restore / ...</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The kind of the affected entity: "User", "IdentityDocument", ...</summary>
    public string EntityType { get; set; } = string.Empty;

    /// <summary>The id of the affected entity. Never any of its personal fields.</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid EntityId { get; set; }

    /// <summary>Who performed the operation. Null for the system itself (cleanup jobs).</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid? ActorId { get; set; }

    /// <summary>The role of the actor at the time of the operation ("Admin", "User", "System").</summary>
    public string? ActorRole { get; set; }

    /// <summary>
    /// The names of the fields that changed. Only the NAMES - never the values, because
    /// the values would carry the personal data.
    /// </summary>
    public List<string> ChangedFields { get; set; } = new();

    /// <summary>The UTC instant of the operation.</summary>
    public DateTime OccurredAt { get; set; }

    /// <summary>
    /// A short, free-text technical detail. It must never contain personal data.
    /// </summary>
    public string? Detail { get; set; }

    /// <summary>
    /// The correlation id of the request. It links the log entry to the HTTP request and
    /// to the application log lines of the same operation.
    /// </summary>
    public string? CorrelationId { get; set; }
}
