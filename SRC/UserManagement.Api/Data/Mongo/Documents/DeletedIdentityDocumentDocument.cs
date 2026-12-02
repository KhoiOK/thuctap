using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// MongoDB document for the <c>deletedIdentityDocuments</c> collection - the quarantine
/// where the dependents of a soft-deleted user are moved to (Phase 2).
///
/// <para>
/// <b>Why.</b> The SQL Server schema deleted the identity documents of a deleted user
/// with a hard <c>DELETE</c> (the FK was <c>NO_ACTION</c>, so the application had to
/// remove them explicitly). On MongoDB - where a soft-delete of the user and the removal
/// of its documents are two independent writes - a failure between the two steps
/// destroys the CCCD data of a person whose record is still active. The documents are
/// therefore MOVED to this collection instead of being deleted: the move is reversible,
/// and the restore path puts them back.
/// </para>
///
/// <para>
/// The documents keep their original shape, so a restore is a plain <c>insert</c>.
/// <see cref="OriginalCollection"/> records where they came from.
/// </para>
/// </summary>
[BsonIgnoreExtraElements]
public sealed class DeletedIdentityDocumentDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    /// <summary>The collection the document was moved out of.</summary>
    public string OriginalCollection { get; set; } = string.Empty;

    /// <summary>The complete original document, kept verbatim.</summary>
    public BsonDocument Original { get; set; } = new();

    /// <summary>The owning user. Kept so the quarantine can be listed per user.</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid UserId { get; set; }

    /// <summary>The UTC instant of the quarantine.</summary>
    public DateTime DeletedAt { get; set; }

    /// <summary>
    /// Why the document was quarantined - normally the soft-delete of the user.
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
