using UserManagement.Web.Services;

namespace UserManagement.Web.ViewModels.Users;

/// <summary>
/// F-03: the OCR processing history of a user, shown on the details page.
/// </summary>
/// <remarks>
/// <para>
/// The history is a list of <b>events</b>: it says what happened to each scan
/// attempt - when, how it ended, how long it took, how good the photo was.
/// It never shows the recognised text or the extracted values: those live in
/// the user's record, and the history must not become a second copy of the
/// personal data.
/// </para>
/// <para>
/// The outcome is the point of the panel. Without it, every failed scan would
/// read the same ("thất bại"), and the administrator could not tell a bad photo
/// from a saturated engine from a network problem - and those three have three
/// completely different fixes.
/// </para>
/// </remarks>
public class OcrHistoryViewModel
{
    /// <summary>The entries, most recent first.</summary>
    public IReadOnlyList<OcrScanHistoryItemDto> Items { get; set; } = Array.Empty<OcrScanHistoryItemDto>();

    /// <summary>True when there is nothing to show (the panel is hidden).</summary>
    public bool IsEmpty => Items.Count == 0;

    /// <summary>The number of successful scans.</summary>
    public int SuccessCount => Items.Count(i => i.Outcome == OcrHistoryOutcomes.Success);

    /// <summary>The number of failed scans.</summary>
    public int FailureCount => Items.Count - SuccessCount;

    /// <summary>
    /// The average duration of the scans that reached the engine, in milliseconds.
    /// </summary>
    /// <remarks>
    /// The scans that never reached it are excluded: a scan that was refused
    /// because the engine was busy has no meaningful duration, and including it
    /// would drag the average down and make a healthy engine look slow.
    /// </remarks>
    public long? AverageDurationMs
    {
        get
        {
            var durations = Items
                .Where(i => i.ProcessingTimeMs is > 0)
                .Select(i => i.ProcessingTimeMs!.Value)
                .ToArray();

            return durations.Length == 0 ? null : (long)durations.Average();
        }
    }

    /// <summary>The human-readable label of an outcome.</summary>
    /// <remarks>
    /// The codes come from the API as a closed enumeration. They are mapped here
    /// so the operator reads a sentence and not a code, and an unknown code is
    /// shown as-is rather than hidden - a new outcome must be visible, not
    /// silently dropped.
    /// </remarks>
    public static string OutcomeLabel(string? outcome) => outcome switch
    {
        OcrHistoryOutcomes.Success => "Thành công",
        OcrHistoryOutcomes.Unreadable => "Không đọc được ảnh",
        OcrHistoryOutcomes.TooLarge => "Ảnh quá lớn",
        OcrHistoryOutcomes.Busy => "Dịch vụ quá tải",
        OcrHistoryOutcomes.Timeout => "Quá thời gian chờ",
        OcrHistoryOutcomes.Unreachable => "Không kết nối được",
        OcrHistoryOutcomes.UnsupportedMedia => "Tệp không hợp lệ",
        OcrHistoryOutcomes.Error => "Lỗi không xác định",
        _ => outcome ?? "—"
    };

    /// <summary>The CSS modifier of the outcome badge: <c>ok</c>, <c>warn</c> or <c>bad</c>.</summary>
    /// <remarks>
    /// The three groups are the ones that matter to the operator: it worked, it
    /// was the user's fault (a bad photo), or it was our fault (the engine was
    /// busy or unreachable).
    /// </remarks>
    public static string OutcomeBadgeClass(string? outcome) => outcome switch
    {
        OcrHistoryOutcomes.Success => "ocr-outcome ocr-outcome-ok",
        OcrHistoryOutcomes.Unreadable => "ocr-outcome ocr-outcome-warn",
        OcrHistoryOutcomes.TooLarge => "ocr-outcome ocr-outcome-warn",
        OcrHistoryOutcomes.UnsupportedMedia => "ocr-outcome ocr-outcome-warn",
        _ => "ocr-outcome ocr-outcome-bad"
    };

    /// <summary>The CSS modifier of a quality badge (F-02).</summary>
    public static string QualityBadgeClass(string? level) => level switch
    {
        "good" => "ocr-quality ocr-quality-good",
        "acceptable" => "ocr-quality ocr-quality-acceptable",
        "poor" => "ocr-quality ocr-quality-poor",
        "unusable" => "ocr-quality ocr-quality-unusable",
        _ => "ocr-quality ocr-quality-none"
    };

    /// <summary>The human-readable label of a quality level (F-02).</summary>
    public static string QualityLabel(string? level) => level switch
    {
        "good" => "Ảnh tốt",
        "acceptable" => "Ảnh chấp nhận được",
        "poor" => "Ảnh kém",
        "unusable" => "Ảnh không đọc được",
        _ => "—"
    };

    /// <summary>
    /// The human-readable label of a document type.
    /// </summary>
    /// <remarks>
    /// The API sends the name of the enum, in lower case ("cccd"). It is mapped
    /// here so the panel reads "CCCD" and not "cccd" - the same convention the
    /// details page uses for the documents themselves.
    /// </remarks>
    public static string DocumentTypeLabel(string? documentType) => documentType?.ToLowerInvariant() switch
    {
        "cccd" => "CCCD",
        "cmnd" => "CMND",
        "passport" => "Passport",
        _ => documentType ?? "—"
    };
}
