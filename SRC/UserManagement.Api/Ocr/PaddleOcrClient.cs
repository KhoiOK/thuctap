using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using UserManagement.Api.Entities;
using UserManagement.Api.Observability;

namespace UserManagement.Api.Ocr;

/// <summary>
/// Raised when the OCR engine is unreachable, times out, or answers with an error.
/// The API layer turns this into HTTP 503 so the user can still enter the data manually
/// (OCR is optional, never a precondition for saving).
/// </summary>
/// <remarks>
/// The exception carries the <b>outcome</b> of the scan (Phase 9, F-03): "busy",
/// "timeout", "unreachable" or "error". Those are four different problems with
/// four different fixes, and the history of the scans has to be able to tell them
/// apart - otherwise it only says "it failed", which is useless.
/// </remarks>
public class OcrUnavailableException : Exception
{
    public OcrUnavailableException(string message) : base(message) { }

    public OcrUnavailableException(string message, Exception inner) : base(message, inner) { }

    /// <summary>
    /// The outcome of the scan. One of the values of
    /// <see cref="UserManagement.Api.Entities.OcrScanOutcome"/>.
    /// </summary>
    public string Outcome { get; init; } = OcrScanOutcome.Error;
}

/// <summary>
/// Raised when the OCR engine ran but could not read anything useful from the images.
/// The API layer turns this into HTTP 400.
/// </summary>
/// <remarks>
/// The exception carries the <b>quality of the photo</b> (Phase 9, F-02) when the
/// engine reported one. That is the whole point: an unreadable photo is exactly
/// the case where the administrator needs to know <i>why</i> - "the photo is
/// blurry" instead of a bare "nothing could be read". Without it, the quality
/// would only ever reach the user in the cases that already worked.
/// </remarks>
public class OcrUnreadableException : Exception
{
    public OcrUnreadableException(string message) : base(message) { }

    public OcrUnreadableException(string message, PaddleOcrQuality? quality) : base(message)
    {
        Quality = quality;
    }

    /// <summary>
    /// The quality of the photo, when the engine reported one. Null when the
    /// engine is older, or when it did not measure the quality.
    /// </summary>
    public PaddleOcrQuality? Quality { get; }

    /// <summary>
    /// The outcome of the scan (Phase 9, F-03). One of the values of
    /// <see cref="UserManagement.Api.Entities.OcrScanOutcome"/>.
    /// </summary>
    public string Outcome { get; init; } = OcrScanOutcome.Unreadable;
}

/// <summary>
/// HTTP client for the PaddleOCR service. Speaks the REST contract described in
/// <c>OCR-Cloudinary-Spec.md</c> §3.2.
/// </summary>
public interface IPaddleOcrClient
{
    /// <summary>
    /// Sends the front (and optionally back) image to the OCR engine and returns the raw
    /// response. Throws <see cref="OcrUnavailableException"/> when the service cannot be
    /// reached and <see cref="OcrUnreadableException"/> when nothing could be read.
    /// </summary>
    Task<PaddleOcrResponse> RecognizeAsync(
        Stream frontImage,
        Stream backImage,
        string documentType,
        CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether the OCR service is up AND ready to run an inference.
    /// </summary>
    /// <remarks>
    /// The service separates liveness ("the process answers") from readiness ("the model
    /// is loaded"). The readiness probe is the one that matters here: a service whose
    /// model is still loading would answer every scan request with a multi-second wait
    /// for the model load, so it must be reported as unhealthy.
    /// </remarks>
    Task<bool> IsHealthyAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Returns the operational state of the OCR service for the health endpoint:
    /// whether it is ready, and the reason when it is not.
    /// </summary>
    Task<OcrServiceHealth> GetHealthAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The health of the OCR service, as reported by its readiness probe.
/// </summary>
/// <param name="IsReady">True when the model is loaded and the engine can run an inference.</param>
/// <param name="State">The lifecycle state of the engine ("ready", "loading", "failed", ...).</param>
/// <param name="Reason">Why the service is not ready, when it is not.</param>
public record OcrServiceHealth(bool IsReady, string State, string? Reason);

public class PaddleOcrClient : IPaddleOcrClient
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly OcrOptions _options;
    private readonly ILogger<PaddleOcrClient> _logger;

    public PaddleOcrClient(
        HttpClient http,
        Microsoft.Extensions.Options.IOptions<OcrOptions> options,
        ILogger<PaddleOcrClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PaddleOcrResponse> RecognizeAsync(
        Stream frontImage,
        Stream backImage,
        string documentType,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            throw new OcrUnavailableException("OCR:BaseUrl chưa được cấu hình.");
        }

        if (frontImage.CanSeek) frontImage.Position = 0;
        if (backImage.CanSeek) backImage.Position = 0;

        using var form = new MultipartFormDataContent();

        var frontContent = new StreamContent(frontImage);
        frontContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(frontContent, "front", "front.jpg");

        if (backImage is not null)
        {
            var backContent = new StreamContent(backImage);
            backContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(backContent, "back", "back.jpg");
        }

        form.Add(new StringContent(documentType), "documentType");

        HttpResponseMessage response;
        var started = System.Diagnostics.Stopwatch.StartNew();

        // The queue length: the number of scans that are waiting for the engine
        // right now. It is incremented for the duration of the call, so the gauge
        // shows the real concurrency and not a counter that drifts.
        ApiMetrics.OcrQueueLength.Add(1);
        try
        {
            try
            {
                response = await _http.PostAsync($"{_options.BaseUrl.TrimEnd('/')}/ocr/identity-document", form, cancellationToken);
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                ApiMetrics.OcrScans.Increment(1, ("outcome", OcrScanOutcome.Timeout));
                ApiMetrics.OcrScanDuration.Observe(started.Elapsed.TotalMilliseconds);
                throw new OcrUnavailableException("Dịch vụ quét tự động không phản hồi trong thời gian cho phép.", ex)
                {
                    Outcome = OcrScanOutcome.Timeout
                };
            }
            catch (HttpRequestException ex)
            {
                ApiMetrics.OcrScans.Increment(1, ("outcome", OcrScanOutcome.Unreachable));
                ApiMetrics.OcrScanDuration.Observe(started.Elapsed.TotalMilliseconds);
                throw new OcrUnavailableException("Không thể kết nối tới dịch vụ quét tự động.", ex)
                {
                    Outcome = OcrScanOutcome.Unreachable
                };
            }

            // Only the timing and the size of the response are logged - never the images
            // and never the recognized text (they contain personal data).
            _logger.LogInformation(
                "OCR engine call finished in {ElapsedMs} ms (HTTP {StatusCode}).",
                started.ElapsedMilliseconds,
                (int)response.StatusCode);

            // The duration of the scan and its outcome. The outcome is a fixed
            // enumeration: no file path, no document number, no recognized text.
            ApiMetrics.OcrScanDuration.Observe(started.Elapsed.TotalMilliseconds);
            ApiMetrics.OcrScans.Increment(1, ("outcome", OutcomeOf(response.StatusCode)));

            // A 503 from the OCR service means the ENGINE is saturated - the
            // backpressure refused the scan. It is counted apart from the other
            // errors, because it is the signal that says "the OCR service needs
            // more capacity", not "the OCR service is broken".
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                ApiMetrics.OcrQueueRejections.Increment(1);
            }
        }
        finally
        {
            ApiMetrics.OcrQueueLength.Add(-1);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest)
            {
                // The engine could not read the photo. This is THE case where the
                // quality matters most, so the body is parsed for it: the answer
                // must say WHY the scan failed, not only that it failed.
                var quality = TryReadQuality(body);
                var message = TryReadError(body) ?? "Không nhận dạng được vùng chữ trên ảnh giấy tờ.";
                throw new OcrUnreadableException(message, quality)
                {
                    Outcome = OcrScanOutcome.Unreadable
                };
            }

            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            {
                // The OCR service rejected the upload: too large, or too many pixels.
                // The message names the limit, so the user knows what to change.
                var message = TryReadError(body)
                    ?? "Ảnh tải lên quá lới. Vui lòng chụp lại với kích thước nhờ hơn.";
                throw new OcrUnreadableException(message)
                {
                    Outcome = OcrScanOutcome.TooLarge
                };
            }

            if (response.StatusCode == HttpStatusCode.UnsupportedMediaType)
            {
                // The file is not a real image, whatever the client declared.
                var message = TryReadError(body)
                    ?? "Tệp tải lên không phải là ảnh hợp lệ.";
                throw new OcrUnreadableException(message)
                {
                    Outcome = OcrScanOutcome.UnsupportedMedia
                };
            }

            if ((int)response.StatusCode >= 500)
            {
                // 503 means the engine is saturated (the backpressure), not that
                // it is broken. The message says so, so the user is told to
                // retry instead of giving up on the scanning feature.
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    var busy = TryReadError(body);
                    throw new OcrUnavailableException(
                        busy ?? "Dịch vụ quét tự động đang quá tải, vui lòng thử lại sau.")
                    {
                        Outcome = OcrScanOutcome.Busy
                    };
                }

                throw new OcrUnavailableException("Dịch vụ quét tự động đang gặp sự cố.")
                {
                    Outcome = OcrScanOutcome.Error
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new OcrUnavailableException($"Dịch vụ quét tự động trả về mã {(int)response.StatusCode}.")
                {
                    Outcome = OcrScanOutcome.Error
                };
            }

            PaddleOcrResponse? payload;
            try
            {
                payload = JsonSerializer.Deserialize<PaddleOcrResponse>(body, JsonOpts);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "OCR service returned a malformed payload.");
                throw new OcrUnavailableException("Dịch vụ quét tự động trả về dữ liệu không hợp lệ.", ex)
                {
                    Outcome = OcrScanOutcome.Error
                };
            }

            if (payload is null)
            {
                throw new OcrUnavailableException("Dịch vụ quét tự động trả về phản hồi rỗng.")
                {
                    Outcome = OcrScanOutcome.Error
                };
            }

            if (!payload.Success)
            {
                throw new OcrUnreadableException(
                    payload.Error ?? "Không nhận dạng được thông tin trên ảnh giấy tờ.",
                    payload.Quality)
                {
                    Outcome = OcrScanOutcome.Unreadable
                };
            }

            return payload;
        }
    }

    /// <summary>
    /// Maps the status of the OCR service to a fixed outcome label.
    /// </summary>
    /// <remarks>
    /// The label set is a closed enumeration, so the metric has a bounded number
    /// of time series. The 503 is reported as "busy" and not as "error": the
    /// backpressure of a saturated engine is a normal condition, and an operator
    /// must be able to tell "the engine is too busy" from "the engine is broken".
    /// </remarks>
    private static string OutcomeOf(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.OK => OcrScanOutcome.Success,
        HttpStatusCode.UnprocessableEntity => OcrScanOutcome.Unreadable,
        HttpStatusCode.BadRequest => OcrScanOutcome.Unreadable,
        HttpStatusCode.RequestEntityTooLarge => OcrScanOutcome.TooLarge,
        HttpStatusCode.UnsupportedMediaType => OcrScanOutcome.UnsupportedMedia,
        HttpStatusCode.ServiceUnavailable => OcrScanOutcome.Busy,
        _ when (int)statusCode >= 500 => OcrScanOutcome.Error,
        _ => OcrScanOutcome.Error
    };

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        var health = await GetHealthAsync(cancellationToken);
        return health.IsReady;
    }

    public async Task<OcrServiceHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return new OcrServiceHealth(false, "not_configured", "Dịch vụ quét tự động chưa được cấu hình.");
        }

        try
        {
            // The READINESS probe, not the legacy `/health`: the service answers 503
            // until the model is loaded, and a service that is still loading must not
            // be reported as healthy.
            using var response = await _http.GetAsync(
                $"{_options.BaseUrl.TrimEnd('/')}/health/ready",
                cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return new OcrServiceHealth(true, "ready", null);
            }

            // The service is up but not ready - read the reason, it names the state.
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var state = TryReadString(body, "state") ?? "not_ready";
            var reason = TryReadString(body, "reason")
                ?? "Dịch vụ quét tự động chưa sẵn sàng.";
            return new OcrServiceHealth(false, state, reason);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new OcrServiceHealth(false, "unreachable", "Không thể kết nối tới dịch vụ quét tự động.");
        }
    }

    /// <summary>
    /// Reads a string property from a JSON body. Returns null when the body is not
    /// JSON or when the property is missing.
    /// </summary>
    private static string? TryReadString(string body, string property)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        catch (JsonException)
        {
            // Not JSON - fall through and return null.
        }

        return null;
    }

    private static string? TryReadError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                return error.GetString();
            }
            if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
            {
                return detail.GetString();
            }
        }
        catch (JsonException)
        {
            // Not JSON - fall through and return null.
        }

        return null;
    }

    /// <summary>
    /// Reads the quality of the photo out of an error body (Phase 9, F-02).
    /// </summary>
    /// <remarks>
    /// The engine answers 422 with a body that carries the quality next to the
    /// error, because an unreadable photo is exactly the case where the
    /// administrator needs to know WHY. A body that does not carry one - an
    /// older engine, or a proxy that rewrote the response - is not an error:
    /// the scan simply has no quality to report.
    /// </remarks>
    private static PaddleOcrQuality? TryReadQuality(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("quality", out var quality)
                || quality.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return quality.Deserialize<PaddleOcrQuality>(JsonOpts);
        }
        catch (JsonException)
        {
            // Not JSON, or a shape we do not understand - the scan still works,
            // it simply has no quality to report.
        }
        catch (NotSupportedException)
        {
            // The payload does not match the model - same conclusion.
        }

        return null;
    }
}
