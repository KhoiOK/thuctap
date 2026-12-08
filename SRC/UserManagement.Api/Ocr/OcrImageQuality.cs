namespace UserManagement.Api.Ocr;

/// <summary>
/// The quality of a scanned photo (Phase 9, F-02).
/// </summary>
/// <remarks>
/// <para>
/// The upload guard of Phase 3 rejects what is <i>technically</i> unusable - a
/// file that is too big, a decompression bomb, a format the decoder does not
/// understand. But a photo that is blurry, dark, glared or cut off passes
/// every technical check and produces garbage OCR. The administrator finds out
/// only when the extracted fields are empty, with no explanation of why.
/// </para>
/// <para>
/// This is that explanation. It is <b>advisory</b>: a poor photo never blocks
/// the scan, because the administrator may still be able to read the card, and
/// refusing to scan would be worse than scanning badly. An unrecoverable
/// error is an error; a quality problem is a hint.
/// </para>
/// <para>
/// Nothing here holds personal data: it is a score, a level and a list of
/// issue codes. The content of the image is never part of it.
/// </para>
/// </remarks>
/// <param name="Score">The score of the photo, between 0 and 1. Higher is better.</param>
/// <param name="Level">The level of the photo: "good", "acceptable", "poor" or "unusable".</param>
/// <param name="Issues">The problems that were found, as a closed set of codes.</param>
/// <param name="Sharpness">The sharpness of the photo, between 0 and 1.</param>
/// <param name="Brightness">The brightness of the photo, between 0 and 1.</param>
/// <param name="Contrast">The contrast of the photo, between 0 and 1.</param>
/// <param name="Coverage">The fraction of the frame that the card occupies, between 0 and 1.</param>
public sealed record OcrImageQuality(
    double Score,
    string Level,
    IReadOnlyList<string> Issues,
    double Sharpness,
    double Brightness,
    double Contrast,
    double Coverage)
{
    /// <summary>The levels of the quality. A closed enumeration, on purpose.</summary>
    public const string LevelGood = "good";
    public const string LevelAcceptable = "acceptable";
    public const string LevelPoor = "poor";
    public const string LevelUnusable = "unusable";

    /// <summary>
    /// The issue codes. A closed enumeration too, so the frontend can map each
    /// of them to a message without a lookup table that could drift.
    /// </summary>
    public const string IssueBlurry = "blurry";
    public const string IssueTooDark = "too-dark";
    public const string IssueOverexposed = "overexposed";
    public const string IssueLowContrast = "low-contrast";
    public const string IssueCardTooSmall = "card-too-small";

    /// <summary>
    /// The levels that mean the administrator should retake the photo.
    /// </summary>
    /// <remarks>
    /// The "acceptable" level is NOT in this set: a photo that is merely
    /// acceptable produced a result that can be reviewed, and telling the user
    /// to retake it would be noise.
    /// </remarks>
    public static bool IsPoor(string? level)
        => level is LevelPoor or LevelUnusable;

    /// <summary>
    /// Maps the raw quality of the engine onto the domain model.
    /// </summary>
    /// <returns>
    /// The quality, or <c>null</c> when the engine did not report one - an
    /// older engine simply has no quality, and that must not fail the scan.
    /// </returns>
    public static OcrImageQuality? FromEngine(PaddleOcrQuality? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var level = raw.Level ?? LevelUnusable;
        var issues = raw.Issues ?? new List<string>();

        // The level is clamped to the known set. An engine that reports a
        // level we do not know would otherwise produce a badge class that
        // does not exist, and a label that does not exist in the metrics.
        if (level is not (LevelGood or LevelAcceptable or LevelPoor or LevelUnusable))
        {
            level = LevelUnusable;
        }

        return new OcrImageQuality(
            raw.Score,
            level,
            issues,
            raw.Sharpness,
            raw.Brightness,
            raw.Contrast,
            raw.Coverage);
    }
}
