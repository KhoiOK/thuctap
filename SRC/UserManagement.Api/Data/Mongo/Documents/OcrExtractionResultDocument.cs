using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// MongoDB document for the <c>ocrExtractionResults</c> collection - the audit trail of
/// every OCR scan attempt (BR-13, BR-15).
///
/// It is a separate collection because:
/// - it grows much faster than the users collection and is only ever queried by scan id,
///   by user, or by expiry date;
/// - the cleanup job has to delete the expired records in bulk without touching the
///   business data;
/// - it holds raw engine output (potentially large JSON) that must not slow down the
///   user reads.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class OcrExtractionResultDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    [BsonRepresentation(BsonType.String)]
    public Guid UserId { get; set; }

    /// <summary>Public identifier of this scan, returned to the client by API-12.</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid ScanId { get; set; }

    /// <summary>1=CCCD, 2=CMND, 3=Passport.</summary>
    public int DocumentType { get; set; }

    /// <summary>1=Completed, 2=Failed, 3=Confirmed, 4=Expired, 5=Discarded.</summary>
    public int Status { get; set; }

    /// <summary>Temporary Cloudinary public id of the front image.</summary>
    public string? FrontImagePublicId { get; set; }

    /// <summary>Temporary Cloudinary public id of the back image.</summary>
    public string? BackImagePublicId { get; set; }

    /// <summary>The identity document created from this scan, once confirmed.</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid? DocumentId { get; set; }

    /// <summary>Raw JSON returned by the OCR engine.</summary>
    public string? RawResult { get; set; }

    /// <summary>JSON of the normalized fields shown in the auto-fill form.</summary>
    public string? ExtractedFields { get; set; }

    public int? ProcessingTimeMs { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The outcome of the scan: "success", "unreadable", "too_large", "busy",
    /// "timeout", "unreachable" or "error". See
    /// <see cref="UserManagement.Api.Entities.OcrExtractionResult.Outcome"/>.
    /// </summary>
    public string? Outcome { get; set; }

    /// <summary>
    /// The quality level of the photo: "good", "acceptable", "poor" or
    /// "unusable". See
    /// <see cref="UserManagement.Api.Entities.OcrExtractionResult.QualityLevel"/>.
    /// </summary>
    public string? QualityLevel { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the temporary images expire and must be cleaned up (BR-15).</summary>
    public DateTime? ExpiresAt { get; set; }
}
