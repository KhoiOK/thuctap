using System.Text.Json.Serialization;

namespace UserManagement.Web.Services;

/// <summary>
/// Response of API-12 (OCR scan). Mirrors the Backend's
/// <c>OcrScanResponse</c>.
/// </summary>
public sealed record OcrScanResponseDto(
    [property: JsonPropertyName("scanId")] Guid ScanId,
    [property: JsonPropertyName("documentType")] string DocumentType,
    [property: JsonPropertyName("fields")] IReadOnlyDictionary<string, OcrFieldDto> Fields,
    [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings,
    [property: JsonPropertyName("processingTimeMs")] int ProcessingTimeMs,
    [property: JsonPropertyName("quality")] OcrQualityDto? Quality = null);

/// <summary>
/// The quality of the scanned photo (Phase 9, F-02).
/// </summary>
/// <remarks>
/// It is ADVISORY: it never blocks the scan. It only tells the administrator
/// WHY a result is empty - "the photo is blurry" instead of an empty form
/// with no explanation.
/// </remarks>
public sealed record OcrQualityDto(
    [property: JsonPropertyName("score")] double Score,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("issues")] IReadOnlyList<string> Issues,
    [property: JsonPropertyName("sharpness")] double Sharpness,
    [property: JsonPropertyName("brightness")] double Brightness,
    [property: JsonPropertyName("contrast")] double Contrast,
    [property: JsonPropertyName("coverage")] double Coverage);

/// <summary>
/// One extracted field. <see cref="IsValid"/> tells the frontend whether the value
/// passed the business validation (BR-14).
/// </summary>
public sealed record OcrFieldDto(
    [property: JsonPropertyName("value")] string? Value,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("isValid")] bool IsValid,
    [property: JsonPropertyName("isInferred")] bool IsInferred)
{
    /// <summary>The field has a usable value.</summary>
    public bool HasValue => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>
/// Payload of API-13 (OCR confirm). Sent when the user saves the reviewed form.
/// </summary>
public sealed record OcrConfirmRequest(
    [property: JsonPropertyName("scanId")] Guid ScanId,
    [property: JsonPropertyName("documentType")] string DocumentType,
    [property: JsonPropertyName("documentNumber")] string DocumentNumber,
    [property: JsonPropertyName("issuedDate")] DateOnly? IssuedDate,
    [property: JsonPropertyName("expiryDate")] DateOnly? ExpiryDate);

/// <summary>
/// Response of API-12b (OCR preview). Mirrors the Backend's <c>OcrPreviewResponse</c>.
/// It carries the extracted fields but no <c>scanId</c>: a preview is not persisted
/// and cannot be confirmed - it only pre-fills the Quick Create form.
/// </summary>
public sealed record OcrPreviewResponseDto(
    [property: JsonPropertyName("documentType")] string DocumentType,
    [property: JsonPropertyName("fields")] IReadOnlyDictionary<string, OcrFieldDto> Fields,
    [property: JsonPropertyName("warnings")] IReadOnlyList<string> Warnings,
    [property: JsonPropertyName("processingTimeMs")] int ProcessingTimeMs,
    [property: JsonPropertyName("quality")] OcrQualityDto? Quality = null);

/// <summary>
/// The outcomes of an OCR scan (Phase 9, F-03).
/// </summary>
/// <remarks>
/// It is the same closed enumeration as the label of the metric
/// <c>api_ocr_scans_total</c>, so the persisted history and the live metric can
/// be compared directly.
/// </remarks>
public static class OcrHistoryOutcomes
{
    public const string Success = "success";
    public const string Unreadable = "unreadable";
    public const string TooLarge = "too_large";
    public const string Busy = "busy";
    public const string Timeout = "timeout";
    public const string Unreachable = "unreachable";
    public const string UnsupportedMedia = "unsupported_media";
    public const string Error = "error";
}

/// <summary>
/// One entry of the OCR processing history of a user (Phase 9, F-03).
/// </summary>
/// <remarks>
/// It is a list of <b>events</b>: it says what happened to each scan attempt, and
/// it does NOT carry the recognised text or the extracted values. Those live in
/// the user's record, where they belong.
/// </remarks>
public sealed record OcrScanHistoryItemDto(
    [property: JsonPropertyName("scanId")] Guid ScanId,
    [property: JsonPropertyName("scannedAtUtc")] DateTime ScannedAtUtc,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("processingTimeMs")] int? ProcessingTimeMs,
    [property: JsonPropertyName("documentType")] string DocumentType,
    [property: JsonPropertyName("qualityLevel")] string? QualityLevel,
    [property: JsonPropertyName("documentId")] Guid? DocumentId,
    [property: JsonPropertyName("errorMessage")] string? ErrorMessage);
