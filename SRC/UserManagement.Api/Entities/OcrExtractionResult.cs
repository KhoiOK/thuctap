namespace UserManagement.Api.Entities;

/// <summary>
/// Audit record of a single OCR scan attempt on an identity document (BR-13, BR-15).
/// Stores the temporary Cloudinary public ids, the raw engine output and the normalized
/// fields so scans can be traced and so the quality of the extraction can be improved
/// later. Temporary images referenced here are deleted 24 hours after the scan.
/// </summary>
public class OcrExtractionResult
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    /// <summary>Public identifier of this scan, returned to the client by API-12.</summary>
    public Guid ScanId { get; set; } = Guid.NewGuid();

    public DocumentType DocumentType { get; set; }

    public OcrScanStatus Status { get; set; }

    /// <summary>Temporary Cloudinary public id of the front image (null if upload failed).</summary>
    public string? FrontImagePublicId { get; set; }

    /// <summary>Temporary Cloudinary public id of the back image (null if upload failed).</summary>
    public string? BackImagePublicId { get; set; }

    /// <summary>The identity document created from this scan, once confirmed.</summary>
    public Guid? DocumentId { get; set; }

    /// <summary>Raw JSON returned by the OCR engine.</summary>
    public string? RawResult { get; set; }

    /// <summary>JSON of the normalized fields (the values shown in the auto-fill form).</summary>
    public string? ExtractedFields { get; set; }

    public int? ProcessingTimeMs { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The outcome of the scan, as a closed enumeration (Phase 9, F-03).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <see cref="OcrScanStatus"/> says WHERE the scan ended up ("completed",
    /// "failed", "confirmed") - it is the state of the record. The outcome says
    /// HOW the scan ended: it is the reason of a failure.
    /// </para>
    /// <para>
    /// The two are not redundant. A "failed" scan is a failure because the photo
    /// was blurry ("unreadable"), because the file was too large ("too_large"),
    /// because the engine was saturated ("busy") or because it could not be
    /// reached at all ("unreachable"). Those are four different problems with
    /// four different fixes, and without the outcome the history only says
    /// "it failed" - which is useless.
    /// </para>
    /// <para>
    /// The values are the SAME closed enumeration as the metric
    /// <c>api_ocr_scans_total</c>, so the two can be compared directly.
    /// </para>
    /// </remarks>
    public string? Outcome { get; set; }

    /// <summary>
    /// The quality level of the photo (Phase 9, F-02, read by F-03).
    /// </summary>
    /// <remarks>
    /// It is the level ("good", "acceptable", "poor", "unusable") and NOT the
    /// score: a level is a closed enumeration, so it can be counted and grouped
    /// without creating one bucket per scan. The detail of the measurement
    /// lives in <see cref="RawResult"/>.
    /// </remarks>
    public string? QualityLevel { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the temporary images expire and must be cleaned up (BR-15). Defaults to 24 hours
    /// after the scan.
    /// </summary>
    public DateTime? ExpiresAt { get; set; }

    // Navigation
    public User? User { get; set; }

    public IdentityDocument? Document { get; set; }
}
