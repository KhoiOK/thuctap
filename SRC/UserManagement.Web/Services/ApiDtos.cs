using System.Text.Json.Serialization;

namespace UserManagement.Web.Services;

/// <summary>
/// API response DTOs that mirror the Backend's DTOs. Kept as separate types in the
/// Web project so we don't take a dependency on the Api project.
/// </summary>
public sealed record PagedResultDto<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalItems,
    int TotalPages);

public sealed record UserListItemDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phoneNumber")] string PhoneNumber,
    [property: JsonPropertyName("gender")] string? Gender,
    [property: JsonPropertyName("identityDocumentCount")] int IdentityDocumentCount,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt);

public sealed record UserDetailDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phoneNumber")] string PhoneNumber,
    [property: JsonPropertyName("dateOfBirth")] DateOnly? DateOfBirth,
    [property: JsonPropertyName("gender")] string? Gender,
    [property: JsonPropertyName("address")] string? Address,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime? UpdatedAt,
    [property: JsonPropertyName("identityDocuments")] IReadOnlyList<IdentityDocumentListItemDto> IdentityDocuments);

public sealed record IdentityDocumentListItemDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("documentType")] string DocumentType,
    [property: JsonPropertyName("documentNumber")] string DocumentNumber,
    [property: JsonPropertyName("issuedDate")] DateOnly? IssuedDate,
    [property: JsonPropertyName("expiryDate")] DateOnly? ExpiryDate,
    [property: JsonPropertyName("hasBackImage")] bool HasBackImage,
    [property: JsonPropertyName("frontImageUrl")] string? FrontImageUrl,
    [property: JsonPropertyName("backImageUrl")] string? BackImageUrl,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTime? UpdatedAt);

/// <summary>
/// A soft-deleted user (Phase 7).
/// </summary>
public sealed record DeletedUserListItemDto(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phoneNumber")] string PhoneNumber,
    [property: JsonPropertyName("createdAt")] DateTime CreatedAt,
    [property: JsonPropertyName("deletedAt")] DateTime? DeletedAt);

public sealed record UserUpsertRequest([property: JsonPropertyName("fullName")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phoneNumber")] string PhoneNumber,
    [property: JsonPropertyName("dateOfBirth")] DateOnly? DateOfBirth,
    [property: JsonPropertyName("gender")] string? Gender,
    [property: JsonPropertyName("address")] string? Address);

/// <summary>
/// One asset that lives on the CDN but is not referenced by any live record (Phase 6).
/// </summary>
/// <remarks>
/// The DTO carries the **public id** and a technical kind. It never carries a name, a
/// document number, a date of birth or any other personal data - the report is about
/// assets, not about people.
/// </remarks>
public sealed record OrphanedAssetDto(
    [property: JsonPropertyName("publicId")] string PublicId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("detail")] string Detail);

/// <summary>
/// The reconciliation report of the file storage (Phase 6, API-14).
/// </summary>
public sealed record FileReconciliationDto(
    [property: JsonPropertyName("checkedAtUtc")] DateTime CheckedAtUtc,
    [property: JsonPropertyName("referencedAssetCount")] int ReferencedAssetCount,
    [property: JsonPropertyName("pendingDeletionCount")] long PendingDeletionCount,
    [property: JsonPropertyName("abandonedDeletionCount")] long AbandonedDeletionCount,
    [property: JsonPropertyName("orphanCount")] int OrphanCount,
    [property: JsonPropertyName("orphans")] IReadOnlyList<OrphanedAssetDto> Orphans);

/// <summary>
/// The counters of the durable deletion queue (Phase 6, API-15).
/// </summary>
public sealed record FileStorageQueueStatusDto(
    [property: JsonPropertyName("configured")] bool Configured,
    [property: JsonPropertyName("pendingDeletions")] long PendingDeletions,
    [property: JsonPropertyName("abandonedDeletions")] long AbandonedDeletions);

/// <summary>
/// Parsed RFC 7807 Problem Details. <see cref="Errors"/> holds field-level validation
/// errors keyed by the API's camelCase field name (e.g. "email", "phoneNumber").
/// </summary>
/// <param name="Quality">
/// The quality of the scanned photo (Phase 9, F-02). It is only present on an OCR
/// failure: an unreadable photo is exactly the case where the administrator needs
/// to know WHY. It is null everywhere else.
/// </param>
public sealed record ProblemDetailsDto(
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("status")] int? Status,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("instance")] string? Instance,
    [property: JsonPropertyName("traceId")] string? TraceId,
    [property: JsonPropertyName("errors")] IDictionary<string, string[]>? Errors,
    [property: JsonPropertyName("quality")] OcrQualityDto? Quality = null)
{
    /// <summary>
    /// Best-effort user-facing message. Falls back to a generic copy based on status code.
    /// </summary>
    public string GetDisplayMessage() => Detail ?? Title ?? GetDefaultForStatus();

    private string GetDefaultForStatus() => Status switch
    {
        400 => "Dữ liệu chưa hợp lệ.",
        404 => "Không tìm thấy dữ liệu.",
        409 => "Dữ liệu bị xung đột.",
        413 => "Tệp tải lên vượt quá dung lượng cho phép.",
        415 => "Định dạng tệp không được hỗ trợ.",
        500 => "Đã xảy ra lỗi máy chủ.",
        // The image storage backend is unavailable: the server-side dependency is down,
        // not the user's data. Say so instead of the generic message.
        503 => "Dịch vụ lưu trữ ảnh đang không khả dụng. Vui lòng thử lại sau.",
        _ => "Đã xảy ra lỗi. Vui lòng thử lại."
    };
}
