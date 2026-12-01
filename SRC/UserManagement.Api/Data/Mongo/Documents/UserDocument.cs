using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace UserManagement.Api.Data.Mongo.Documents;

/// <summary>
/// MongoDB document for the <c>users</c> collection.
///
/// Field naming keeps <b>PascalCase</b> (matching the C# property names) so the
/// documents map onto the domain model without a convention pack; only <c>_id</c>
/// follows the MongoDB convention.
///
/// Type mapping (see <c>docs/MongoDB-Migration.md</c>):
/// - <c>Id</c> is the BSON <c>_id</c> and is stored as the canonical string form of the
///   GUID ("D" format, dashes). It stays a string so the exact UUID survives the
///   SQL Server → MongoDB migration and the <c>{id:guid}</c> route binding keeps working.
/// - <c>DateOfBirth</c> is a calendar date and is stored as the ISO string "yyyy-MM-dd".
///   BSON has no date-only type, and using a string avoids every timezone conversion
///   pitfall (a BSON date at UTC midnight would be rendered as the previous day in
///   negative-offset time zones).
/// - <c>CreatedAt</c> / <c>UpdatedAt</c> / <c>DeletedAt</c> are UTC instants stored as
///   BSON dates (millisecond precision).
/// - <c>Gender</c> keeps the numeric value of the <c>Gender</c> enum (1=Male, 2=Female,
///   3=Other) so it matches the <c>tinyint</c> column it replaces.
/// </summary>
[BsonIgnoreExtraElements]
public sealed class UserDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    public string FullName { get; set; } = string.Empty;

    /// <summary>Lower-cased, diacritic-free variant of <see cref="FullName"/> used for search.</summary>
    public string FullNameSearch { get; set; } = string.Empty;

    /// <summary>Always lower-cased (BR-01).</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Normalized phone number (BR-02).</summary>
    public string PhoneNumber { get; set; } = string.Empty;

    /// <summary>Calendar date of birth, "yyyy-MM-dd".</summary>
    public string? DateOfBirth { get; set; }

    /// <summary>1=Male, 2=Female, 3=Other.</summary>
    public int? Gender { get; set; }

    public string? Address { get; set; }

    /// <summary>Soft-delete flag. Documents with <c>true</c> are excluded by every normal query.</summary>
    public bool IsDeleted { get; set; }

    public DateTime? DeletedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
