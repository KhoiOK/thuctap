using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// MongoDB document for the <c>identityDocuments</c> collection.
///
/// The documents are NOT embedded in the user document on purpose:
/// - <c>(documentType, documentNumber)</c> is globally unique across all users, which
///   cannot be expressed by an embedded array without a second collection anyway;
/// - each document has an independent lifecycle (created / updated / deleted on its own
///   route) and an independent Cloudinary asset lifecycle;
/// - the number of documents per user is bounded (at most one per type, so at most 3),
///   so the extra read is cheap and the collection stays small.
///
/// The image binaries are NOT stored here - only the Cloudinary public ids, exactly as in
/// the SQL Server version.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class IdentityDocumentDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    /// <summary>Owning user. Referenced, not embedded.</summary>
    [BsonRepresentation(BsonType.String)]
    public Guid UserId { get; set; }

    /// <summary>1=CCCD, 2=CMND, 3=Passport.</summary>
    public int DocumentType { get; set; }

    /// <summary>Normalized document number (BR-08).</summary>
    public string DocumentNumber { get; set; } = string.Empty;

    /// <summary>Calendar date, "yyyy-MM-dd".</summary>
    public string? IssuedDate { get; set; }

    /// <summary>Calendar date, "yyyy-MM-dd".</summary>
    public string? ExpiryDate { get; set; }

    /// <summary>Cloudinary public id of the front / information-page image.</summary>
    public string FrontImagePublicId { get; set; } = string.Empty;

    /// <summary>Cloudinary public id of the back image. Null for Passport (BR-07).</summary>
    public string? BackImagePublicId { get; set; }

    /// <summary>Cloudinary version of the front image - used to build the ETag.</summary>
    public long? FrontImageVersion { get; set; }

    /// <summary>Cloudinary version of the back image - used to build the ETag.</summary>
    public long? BackImageVersion { get; set; }

    public int? FrontImageWidth { get; set; }

    public int? FrontImageHeight { get; set; }

    public int? BackImageWidth { get; set; }

    public int? BackImageHeight { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
