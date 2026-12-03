using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// A **durable** record of an asset deletion that could not be completed (Phase 6).
///
/// <para>
/// <b>Why this collection exists.</b> The two delete paths of the application
/// (<c>IdentityDocumentService.DeleteAsync</c> and <c>UserService.SoftDeleteAsync</c>)
/// remove the database row FIRST and the Cloudinary asset SECOND. That order is
/// deliberate - the database is the source of truth, and an image that survives is
/// recoverable while a database row that is gone is not - but it has a consequence:
/// when Cloudinary is unreachable the asset stays on the CDN and NO database row
/// points at it any more. Without a durable record the image would live on the CDN
/// forever, holding a copy of somebody's identity document that nothing will ever
/// clean up.
/// </para>
///
/// <para>
/// This document is that record. It is written BEFORE the delete is attempted and it
/// is removed only when the delete actually succeeded, so a crash, a restart or a
/// Cloudinary outage can never lose the obligation.
/// </para>
///
/// <para>
/// <b>What is stored.</b> The public id, the reason the deletion was requested and
/// the retry bookkeeping. NO personal data: the public id is a random-ish asset name
/// and the reason is a technical marker ("UserSoftDelete", "DocumentDelete"), never
/// the name or the document number of the person.
/// </para>
///
/// <para>
/// The record follows the state machine <c>Pending -&gt; Deleted</c> (and
/// <c>Pending -&gt; Failed</c> when an attempt failed). The full four-state machine
/// <c>Pending -&gt; Uploaded -&gt; Linked -&gt; Deleted</c> is documented in
/// <c>docs/PHASE-6-FILE-STORAGE.md</c>; the two middle states live on the asset side
/// (the Cloudinary public id is only known after the upload) and are represented by
/// the upload compensation, not by a document of this kind.
/// </para>
/// </remarks>
[BsonIgnoreExtraElements]
public sealed class PendingFileDeletionDocument
{
    /// <summary>The id of the document.</summary>
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    /// <summary>
    /// The public id of the asset that must be deleted. This is the ONLY field the
    /// retry job needs.
    /// </summary>
    public string PublicId { get; set; } = string.Empty;

    /// <summary>
    /// The unique index on this field is what makes the queue idempotent: the same
    /// asset can be enqueued twice (two delete paths racing, a retry that ran while
    /// the original request was still in flight) and only ONE record survives.
    /// </summary>
    public string PublicIdKey { get; set; } = string.Empty;

    /// <summary>
    /// Why the deletion was requested. A technical marker, never personal data:
    /// "UserSoftDelete", "DocumentDelete", "DocumentReplace", "UploadCompensation".
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// The id of the record that owned the asset, when there was one. It is used by
    /// the reconciliation report only - it is an id, not personal data.
    /// </summary>
    [BsonRepresentation(BsonType.String)]
    public Guid? OwnerId { get; set; }

    /// <summary>When the deletion was first requested (UTC).</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When the last attempt was made (UTC). Null before the first attempt.</summary>
    public DateTime? LastAttemptAt { get; set; }

    /// <summary>How many attempts have been made so far.</summary>
    public int AttemptCount { get; set; }

    /// <summary>
    /// The last error message. Technical only - it is the Cloudinary error text, which
    /// never contains the content of the image.
    /// </summary>
    public string? LastError { get; set; }

    /// <summary>
    /// When the record gives up. A deletion that keeps failing for days is a symptom
    /// of a broken configuration, not of a transient outage - keeping it in the queue
    /// forever would only hide the problem. The record is kept (not deleted) so the
    /// reconciliation report can still list it as a permanent orphan.
    /// </summary>
    public DateTime? AbandonedAt { get; set; }
}
