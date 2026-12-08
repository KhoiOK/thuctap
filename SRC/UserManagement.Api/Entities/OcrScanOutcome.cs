namespace UserManagement.Api.Entities;

/// <summary>
/// The outcome of an OCR scan attempt (Phase 9, F-03).
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="OcrScanStatus"/> says WHERE the scan ended up ("completed",
/// "failed", "confirmed"). The outcome says <b>HOW</b> it ended - it is the
/// reason of a failure.
/// </para>
/// <para>
/// The two are not redundant. A "failed" scan is a failure because the photo was
/// blurry ("unreadable"), because the file was too large ("too_large"), because
/// the engine was saturated ("busy") or because it could not be reached at all
/// ("unreachable"). Those are four different problems with four different
/// fixes, and without the outcome the history would only say "it failed" - which
/// is useless.
/// </para>
/// <para>
/// The values are the <b>same</b> closed enumeration as the label of the metric
/// <c>api_ocr_scans_total</c>, so the persisted history and the live metric can
/// be compared directly. That is deliberate: the dashboard of F-04 reads the
/// history, and an operator reads the metric, and the two must not disagree.
/// </para>
/// <para>
/// It is a closed enumeration on purpose. An open string would let the history
/// grow an unbounded number of distinct values, and every "group by" over it
/// would silently create a bucket per typo.
/// </para>
/// </remarks>
public static class OcrScanOutcome
{
    /// <summary>The scan completed and produced usable fields.</summary>
    public const string Success = "success";

    /// <summary>The engine ran but could not read the images (a blurry or dark photo).</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The upload was rejected: the file was too large or had too many pixels.</summary>
    public const string TooLarge = "too_large";

    /// <summary>The engine was saturated and refused the scan (the backpressure).</summary>
    public const string Busy = "busy";

    /// <summary>The engine did not answer in time.</summary>
    public const string Timeout = "timeout";

    /// <summary>The engine could not be reached at all.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>The file was not an image the decoder could read.</summary>
    public const string UnsupportedMedia = "unsupported_media";

    /// <summary>Anything else that went wrong.</summary>
    public const string Error = "error";

    /// <summary>
    /// Every outcome of the enumeration. The tests use it to prove that the set
    /// did not grow by accident.
    /// </summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        Success,
        Unreadable,
        TooLarge,
        Busy,
        Timeout,
        Unreachable,
        UnsupportedMedia,
        Error
    };

    /// <summary>
    /// True when the given value is one of the known outcomes.
    /// </summary>
    /// <remarks>
    /// It guards the boundary: a value that comes from the database or from a
    /// future version of the engine must not become a new bucket of the
    /// dashboard.
    /// </remarks>
    public static bool IsKnown(string? outcome)
        => outcome is not null && All.Contains(outcome);
}
