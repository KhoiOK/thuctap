using UserManagement.Web.Services;

namespace UserManagement.Web.ViewModels.Users;

/// <summary>
/// SCR-07: state of the automatic identity-document scan inside the SCR-06 form.
/// </summary>
public class OcrScanViewModel
{
    /// <summary>Identifies the scan so the form can be confirmed later.</summary>
    public Guid ScanId { get; set; }

    /// <summary>The fields that were read, keyed by the form field name.</summary>
    public IReadOnlyDictionary<string, OcrFieldDto> Fields { get; set; } =
        new Dictionary<string, OcrFieldDto>();

    /// <summary>Warnings returned by the API (low confidence, invalid values, ...).</summary>
    public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

    /// <summary>How long the scan took on the server (milliseconds).</summary>
    public int ProcessingTimeMs { get; set; }

    /// <summary>
    /// The quality of the scanned photo (Phase 9, F-02). It is null when the
    /// engine did not report one.
    /// </summary>
    /// <remarks>
    /// It is ADVISORY: the panel shows a warning, but the fields are still
    /// filled in. A poor photo never blocks the scan.
    /// </remarks>
    public OcrQualityDto? Quality { get; set; }

    /// <summary>True once a scan has been performed successfully.</summary>
    public bool HasResult => Fields.Count > 0;

    /// <summary>
    /// True when the photo is poor enough that the user should retake it.
    /// </summary>
    /// <remarks>
    /// The "acceptable" level is NOT poor: a photo that is merely acceptable
    /// produced a result that can be reviewed, and telling the user to retake
    /// it would be noise.
    /// </remarks>
    public bool HasPoorQuality =>
        Quality is not null && Quality.Level is "poor" or "unusable";

    /// <summary>
    /// The human-readable messages of the quality issues.
    /// </summary>
    /// <remarks>
    /// The codes come from the API as a closed enumeration, and they are
    /// mapped here so the user reads a sentence and not a code. An unknown
    /// code is ignored rather than shown raw.
    /// </remarks>
    public IReadOnlyList<string> QualityMessages =>
        Quality is null
            ? Array.Empty<string>()
            : Quality.Issues
                .Select(issue => QualityMessagesFor(issue))
                .Where(message => message is not null)
                .Select(message => message!)
                .ToArray();

    private static string? QualityMessagesFor(string issue) => issue switch
    {
        "blurry" => "Ảnh bị mờ, hãy chụp lại với máy ổn định hơn.",
        "too-dark" => "Ảnh quá tối, hãy chụp ở nơi có đủ ánh sáng.",
        "overexposed" => "Ảnh bị chói sáng, hãy tránh hướng ánh sáng trực tiếp.",
        "low-contrast" => "Ảnh có độ tương phản thấp, hãy chụp trên nền đơn sắc.",
        "card-too-small" => "Giấy tờ chiếm quá ít diện tích ảnh, hãy chụp sát hơn.",
        _ => null
    };

    /// <summary>
    /// Returns the value of a field when it may be auto-filled: the value must exist,
    /// pass the business validation and reach the minimum confidence (BR-14).
    /// </summary>
    public string? AutoFillValue(string fieldName, double minConfidence)
    {
        if (!Fields.TryGetValue(fieldName, out var field))
        {
            return null;
        }

        if (!field.HasValue || !field.IsValid)
        {
            return null;
        }

        if (field.Confidence < minConfidence)
        {
            return null;
        }

        return field.Value;
    }

    /// <summary>
    /// Returns the confidence of a field so the UI can show the matching badge.
    /// </summary>
    public double? ConfidenceOf(string fieldName)
        => Fields.TryGetValue(fieldName, out var field) ? field.Confidence : null;

    /// <summary>
    /// The confidence badge kind of a field: <c>high</c>, <c>medium</c>, <c>low</c> or
    /// <c>null</c> when the field was not read at all.
    /// </summary>
    public string? ConfidenceBadge(string fieldName, double minConfidence, double highConfidence)
    {
        if (!Fields.TryGetValue(fieldName, out var field))
        {
            return null;
        }

        if (!field.HasValue)
        {
            return "missing";
        }

        if (field.Confidence >= highConfidence)
        {
            return "high";
        }

        if (field.Confidence >= minConfidence)
        {
            return "medium";
        }

        return "low";
    }
}

/// <summary>
/// The form fields that the OCR engine can fill in.
/// </summary>
/// <remarks>
/// The constant names are the OCR field names the API returns
/// (see <c>docs/OCR-Cloudinary-Spec.md</c> §3.3) - they are NOT the form field
/// names. "issueDate" is the OCR name; "IssuedDate" is the form field.
/// </remarks>
public static class OcrFieldNames
{
    public const string DocumentNumber = "documentNumber";
    public const string IssueDate = "issueDate";
    public const string ExpiryDate = "expiryDate";

    /// <summary>Display names used in the result panel.</summary>
    public static readonly IReadOnlyDictionary<string, string> DisplayNames = new Dictionary<string, string>
    {
        [DocumentNumber] = "Số giấy tờ",
        ["fullName"] = "Họ và tên",
        ["dateOfBirth"] = "Ngày sinh",
        ["gender"] = "Giới tính",
        ["address"] = "Địa chỉ",
        [IssueDate] = "Ngày cấp",
        [ExpiryDate] = "Ngày hết hạn",
        ["authorityNo"] = "Số hiệu"
    };
}
