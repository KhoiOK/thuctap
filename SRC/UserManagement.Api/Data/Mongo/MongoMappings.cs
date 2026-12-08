using System.Globalization;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Conversions between the EF Core entities (the domain model) and the MongoDB
/// documents. Keeping them in one place guarantees that the two representations stay
/// in sync and makes the "one line" changes (e.g. a new column) obvious.
///
/// Time handling:
/// - <see cref="DateTime"/> values are always written as UTC instants. The SQL Server
///   version produced <see cref="DateTimeKind.Unspecified"/> values, which were
///   serialized without a "Z" suffix. The MongoDB driver always returns
///   <see cref="DateTimeKind.Utc"/>, which serializes with "Z" - i.e. the same instant,
///   now unambiguously marked as UTC. The API contract is unchanged (the value is the
///   same instant), only the explicitness improves.
/// - <see cref="DateOnly"/> values (date of birth, issued date, expiry date) are stored
///   as the ISO string "yyyy-MM-dd" because BSON has no date-only type and a BSON date
///   at UTC midnight is rendered as the previous day in negative-offset time zones.
/// </summary>
public static class MongoMappings
{
    /// <summary>The format used for the calendar dates stored inside the documents.</summary>
    public const string DateOnlyFormat = "yyyy-MM-dd";

    // ---------- DateOnly ----------

    public static string? ToDateOnlyString(DateOnly? value)
        => value?.ToString(DateOnlyFormat, CultureInfo.InvariantCulture);

    public static DateOnly? ToDateOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateOnly.TryParseExact(value, DateOnlyFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }

    // ---------- DateTime ----------

    /// <summary>
    /// Normalizes a <see cref="DateTime"/> to UTC. A value with
    /// <see cref="DateTimeKind.Unspecified"/> is assumed to be UTC already (that is what
    /// the SQL Server version stored), so no time shift is introduced.
    /// </summary>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    // ---------- User ----------

    public static UserDocument ToDocument(this User user) => new()
    {
        Id = user.Id,
        FullName = user.FullName,
        FullNameSearch = user.FullNameSearch,
        Email = user.Email,
        PhoneNumber = user.PhoneNumber,
        DateOfBirth = ToDateOnlyString(user.DateOfBirth),
        Gender = user.Gender is null ? null : (int)user.Gender.Value,
        Address = user.Address,
        IsDeleted = user.IsDeleted,
        DeletedAt = user.DeletedAt is null ? null : ToUtc(user.DeletedAt.Value),
        CreatedAt = ToUtc(user.CreatedAt),
        UpdatedAt = user.UpdatedAt is null ? null : ToUtc(user.UpdatedAt.Value)
    };

    public static User ToEntity(this UserDocument document) => new()
    {
        Id = document.Id,
        FullName = document.FullName,
        FullNameSearch = document.FullNameSearch,
        Email = document.Email,
        PhoneNumber = document.PhoneNumber,
        DateOfBirth = ToDateOnly(document.DateOfBirth),
        Gender = document.Gender is null ? null : (Gender)document.Gender.Value,
        Address = document.Address,
        IsDeleted = document.IsDeleted,
        DeletedAt = document.DeletedAt,
        CreatedAt = document.CreatedAt,
        UpdatedAt = document.UpdatedAt
    };

    // ---------- IdentityDocument ----------

    public static IdentityDocumentDocument ToDocument(this IdentityDocument document) => new()
    {
        Id = document.Id,
        UserId = document.UserId,
        DocumentType = (int)document.DocumentType,
        DocumentNumber = document.DocumentNumber,
        IssuedDate = ToDateOnlyString(document.IssuedDate),
        ExpiryDate = ToDateOnlyString(document.ExpiryDate),
        FrontImagePublicId = document.FrontImagePublicId,
        BackImagePublicId = document.BackImagePublicId,
        FrontImageVersion = document.FrontImageVersion,
        BackImageVersion = document.BackImageVersion,
        FrontImageWidth = document.FrontImageWidth,
        FrontImageHeight = document.FrontImageHeight,
        BackImageWidth = document.BackImageWidth,
        BackImageHeight = document.BackImageHeight,
        CreatedAt = ToUtc(document.CreatedAt),
        UpdatedAt = document.UpdatedAt is null ? null : ToUtc(document.UpdatedAt.Value)
    };

    public static IdentityDocument ToEntity(this IdentityDocumentDocument document) => new()
    {
        Id = document.Id,
        UserId = document.UserId,
        DocumentType = (DocumentType)document.DocumentType,
        DocumentNumber = document.DocumentNumber,
        IssuedDate = ToDateOnly(document.IssuedDate),
        ExpiryDate = ToDateOnly(document.ExpiryDate),
        FrontImagePublicId = document.FrontImagePublicId,
        BackImagePublicId = document.BackImagePublicId,
        FrontImageVersion = document.FrontImageVersion,
        BackImageVersion = document.BackImageVersion,
        FrontImageWidth = document.FrontImageWidth,
        FrontImageHeight = document.FrontImageHeight,
        BackImageWidth = document.BackImageWidth,
        BackImageHeight = document.BackImageHeight,
        CreatedAt = document.CreatedAt,
        UpdatedAt = document.UpdatedAt
    };

    /// <summary>
    /// Serializes a document to its raw BSON representation.
    ///
    /// <para>
    /// It is used by the quarantine (Phase 2): the identity documents of a soft-deleted
    /// user are copied into the quarantine in their exact original shape, so that a
    /// restore is a plain insert and nothing can be lost in the round-trip.
    /// </para>
    /// </summary>
    public static BsonDocument ToRawBson<TDocument>(this TDocument document)
        where TDocument : class
    {
        // The driver's own "ToBsonDocument" extension has the same name as a method of
        // this class, so the writer is used directly - otherwise the compiler would
        // bind to THIS method and recurse forever.
        var result = new BsonDocument();
        using var writer = new BsonDocumentWriter(result);
        BsonSerializer.Serialize(writer, document);
        return result;
    }

    // ---------- OcrExtractionResult ----------

    public static OcrExtractionResultDocument ToDocument(this OcrExtractionResult result) => new()
    {
        Id = result.Id,
        UserId = result.UserId,
        ScanId = result.ScanId,
        DocumentType = (int)result.DocumentType,
        Status = (int)result.Status,
        FrontImagePublicId = result.FrontImagePublicId,
        BackImagePublicId = result.BackImagePublicId,
        DocumentId = result.DocumentId,
        RawResult = result.RawResult,
        ExtractedFields = result.ExtractedFields,
        ProcessingTimeMs = result.ProcessingTimeMs,
        ErrorMessage = result.ErrorMessage,
        Outcome = result.Outcome,
        QualityLevel = result.QualityLevel,
        CreatedAt = ToUtc(result.CreatedAt),
        ExpiresAt = result.ExpiresAt is null ? null : ToUtc(result.ExpiresAt.Value)
    };

    public static OcrExtractionResult ToEntity(this OcrExtractionResultDocument document) => new()
    {
        Id = document.Id,
        UserId = document.UserId,
        ScanId = document.ScanId,
        DocumentType = (DocumentType)document.DocumentType,
        Status = (OcrScanStatus)document.Status,
        FrontImagePublicId = document.FrontImagePublicId,
        BackImagePublicId = document.BackImagePublicId,
        DocumentId = document.DocumentId,
        RawResult = document.RawResult,
        ExtractedFields = document.ExtractedFields,
        ProcessingTimeMs = document.ProcessingTimeMs,
        ErrorMessage = document.ErrorMessage,
        Outcome = document.Outcome,
        QualityLevel = document.QualityLevel,
        CreatedAt = document.CreatedAt,
        ExpiresAt = document.ExpiresAt
    };
}
