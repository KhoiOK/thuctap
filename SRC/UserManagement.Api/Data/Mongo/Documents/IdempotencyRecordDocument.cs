using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// A **durable** record of a request that was already answered.
/// </summary>
/// <remarks>
/// <para>
/// The document makes a create operation **idempotent**: the caller sends the
/// same <c>Idempotency-Key</c> twice and gets the SAME answer twice, instead of
/// a second record.
/// </para>
/// <para>
/// The record is stored in MongoDB and not in the memory because the answer has
/// to survive a restart: a client that retries after a network timeout - when
/// the server actually processed the request - must not create a duplicate.
/// </para>
/// <para>
/// The key is scoped to the **actor** (the authenticated caller) and to the
/// **operation**. Two different callers may use the same key value without
/// colliding, and the same caller may use the same key for two different
/// operations without one shadowing the other.
/// </para>
/// <para>
/// The stored response holds the identifiers of the created record, NOT the
/// personal data of the created person - a duplicate request returns the
/// identifier and the client reads the record through the normal endpoint.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class IdempotencyRecordDocument
{
    /// <summary>The id of the document.</summary>
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    /// <summary>The key the caller sent, scoped by the actor and the operation.</summary>
    [BsonElement("scope")]
    public string Scope { get; set; } = string.Empty;

    /// <summary>The actor the request belongs to.</summary>
    [BsonElement("actorId")]
    public string ActorId { get; set; } = string.Empty;

    /// <summary>The operation the key belongs to ("user.create", ...).</summary>
    [BsonElement("operation")]
    public string Operation { get; set; } = string.Empty;

    /// <summary>
    /// The HTTP status code of the ORIGINAL answer, so the replay returns the
    /// same status code.
    /// </summary>
    [BsonElement("statusCode")]
    public int StatusCode { get; set; } = StatusCodes.Status200OK;

    /// <summary>
    /// The identifier of the created record, when the operation created one.
    /// </summary>
    [BsonElement("resourceId")]
    public string? ResourceId { get; set; }

    /// <summary>When the record was written.</summary>
    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the record expires. An expired record is removed by the TTL index of
    /// MongoDB, so the collection does not grow without bound.
    /// </summary>
    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }
}
