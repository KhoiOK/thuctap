using UserManagement.Api.Entities;

namespace UserManagement.Api.DTOs.Users.IdentityDocuments;

/// <summary>
/// One entry of the OCR processing history of a user (Phase 9, F-03).
/// </summary>
/// <remarks>
/// <para>
/// The history is a list of <b>events</b>, not a copy of the data. It says what
/// happened to each scan attempt - when, how it ended, how long it took, how
/// good the photo was - and it does NOT carry the recognised text or the
/// extracted values. Those live in the user's record, where they belong.
/// </para>
/// <para>
/// That distinction is what keeps the retention story simple: the history is an
/// audit trail, with the same lifetime as the other audit data, and it holds no
/// personal data of its own.
/// </para>
/// </remarks>
/// <param name="ScanId">The public identifier of the scan attempt.</param>
/// <param name="ScannedAtUtc">When the attempt happened (UTC).</param>
/// <param name="Outcome">
/// How the scan ended: "success", "unreadable", "too_large", "busy",
/// "timeout", "unreachable", "unsupported_media" or "error".
/// </param>
/// <param name="Status">
/// Where the scan ended up: "Completed", "Failed", "Confirmed", "Expired" or
/// "Discarded".
/// </param>
/// <param name="ProcessingTimeMs">How long the scan took, in milliseconds. Null when the scan never reached the engine.</param>
/// <param name="DocumentType">The type of the document that was scanned.</param>
/// <param name="QualityLevel">
/// The quality level of the photo (Phase 9, F-02): "good", "acceptable",
/// "poor" or "unusable". Null when the engine did not measure it.
/// </param>
/// <param name="DocumentId">The document created from the scan, once it was confirmed.</param>
/// <param name="ErrorMessage">
/// The message of the failure. It never holds personal data: the OCR engine
/// reports what it could not read, not what it read.
/// </param>
public sealed record OcrScanHistoryItemDto(
    Guid ScanId,
    DateTime ScannedAtUtc,
    string Outcome,
    string Status,
    int? ProcessingTimeMs,
    DocumentType DocumentType,
    string? QualityLevel,
    Guid? DocumentId,
    string? ErrorMessage);
