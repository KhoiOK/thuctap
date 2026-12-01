namespace UserManagement.Api.Auth;

/// <summary>
/// The names of the rate limiting policies. They are constants so a typo cannot
/// silently create an unlimited endpoint.
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>The login endpoint - strict.</summary>
    public const string Login = "login";

    /// <summary>The regular API.</summary>
    public const string Api = "api";

    /// <summary>The multipart uploads (identity documents).</summary>
    public const string Upload = "upload";

    /// <summary>The OCR scan / preview endpoints - the most expensive ones.</summary>
    public const string Ocr = "ocr";
}

/// <summary>
/// The rate limit budgets, per client IP and per minute.
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimiting";

    /// <summary>The login attempts per minute and per IP.</summary>
    public int LoginPerMinute { get; set; } = 10;

    /// <summary>The regular API calls per minute and per IP.</summary>
    public int ApiPerMinute { get; set; } = 240;

    /// <summary>The multipart uploads per minute and per IP.</summary>
    public int UploadPerMinute { get; set; } = 60;

    /// <summary>The OCR calls per minute and per IP.</summary>
    public int OcrPerMinute { get; set; } = 20;
}
