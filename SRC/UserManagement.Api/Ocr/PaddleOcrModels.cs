using System.Text.Json.Serialization;

namespace UserManagement.Api.Ocr;

/// <summary>
/// Raw response of the PaddleOCR service (<c>POST /ocr/identity-document</c>).
/// See <c>OCR-Cloudinary-Spec.md</c> §3.2.1.
/// </summary>
public sealed class PaddleOcrResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("engine")]
    public string? Engine { get; set; }

    [JsonPropertyName("documentType")]
    public string? DocumentType { get; set; }

    [JsonPropertyName("fields")]
    public Dictionary<string, PaddleOcrField>? Fields { get; set; }

    [JsonPropertyName("rawText")]
    public Dictionary<string, string>? RawText { get; set; }

    [JsonPropertyName("processingTimeMs")]
    public int ProcessingTimeMs { get; set; }

    /// <summary>
    /// The duration of each stage of the OCR pipeline, in milliseconds. The engine
    /// reports it for monitoring only; it contains no personal data. The property is
    /// optional so an older engine that does not report it still works.
    /// </summary>
    [JsonPropertyName("stageTimingsMs")]
    public Dictionary<string, int>? StageTimingsMs { get; set; }

    /// <summary>
    /// The warnings of the engine. They are advisory messages, and they never carry
    /// personal data.
    /// </summary>
    [JsonPropertyName("warnings")]
    public List<string>? Warnings { get; set; }

    /// <summary>
    /// The quality of the photo (Phase 9, F-02). It is optional so that an older
    /// engine that does not report it still works.
    /// </summary>
    /// <remarks>
    /// The quality is ADVISORY: a poor photo never blocks the scan. It only tells
    /// the administrator WHY a result is empty - "the photo is blurry" instead of
    /// an empty form with no explanation.
    /// </remarks>
    [JsonPropertyName("quality")]
    public PaddleOcrQuality? Quality { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>
/// The quality of a scanned photo, as reported by the OCR engine (Phase 9, F-02).
/// </summary>
/// <remarks>
/// Nothing here holds personal data: it is a score, a level and a list of issue
/// codes. The content of the image is never part of it.
/// </remarks>
public sealed class PaddleOcrQuality
{
    /// <summary>The score, between 0 and 1. Higher is better.</summary>
    [JsonPropertyName("score")]
    public double Score { get; set; }

    /// <summary>
    /// The level of the photo. It is a closed enumeration: "good", "acceptable",
    /// "poor" or "unusable".
    /// </summary>
    [JsonPropertyName("level")]
    public string? Level { get; set; }

    /// <summary>
    /// The problems that were found. The codes are a closed enumeration too:
    /// "blurry", "too-dark", "overexposed", "low-contrast", "card-too-small".
    /// </summary>
    [JsonPropertyName("issues")]
    public List<string>? Issues { get; set; }

    /// <summary>The sharpness of the photo, between 0 and 1.</summary>
    [JsonPropertyName("sharpness")]
    public double Sharpness { get; set; }

    /// <summary>The brightness of the photo, between 0 and 1.</summary>
    [JsonPropertyName("brightness")]
    public double Brightness { get; set; }

    /// <summary>The contrast of the photo, between 0 and 1.</summary>
    [JsonPropertyName("contrast")]
    public double Contrast { get; set; }

    /// <summary>The fraction of the frame that the card occupies, between 0 and 1.</summary>
    [JsonPropertyName("coverage")]
    public double Coverage { get; set; }
}

/// <summary>One field as returned by the OCR engine, before normalization.</summary>
public sealed class PaddleOcrField
{
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("boundingBox")]
    public double[]? BoundingBox { get; set; }
}
