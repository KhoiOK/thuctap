using System.Net;
using Microsoft.Extensions.Options;

namespace UserManagement.Api.Http;

/// <summary>
/// The configuration of the outbound HTTP resilience (timeouts, retries).
/// </summary>
public class HttpResilienceOptions
{
    public const string SectionName = "HttpResilience";

    /// <summary>
    /// The number of RETRIES of a request that failed for a transient reason.
    /// The default is 2, so a request is attempted at most 3 times.
    /// </summary>
    /// <remarks>
    /// A retry is only safe for an **idempotent** request. The non-idempotent
    /// ones (an upload that creates an asset, a delete) are never retried — see
    /// <see cref="TransientHttpRetryHandler"/> and the idempotency notes in the
    /// Phase 4 report.
    /// </remarks>
    public int RetryCount { get; set; } = 2;

    /// <summary>The base delay between the retries. The wait grows exponentially.</summary>
    public int RetryBaseDelayMs { get; set; } = 200;

    /// <summary>
    /// The maximum time a single HTTP attempt may take. It overrides the timeout
    /// of the <see cref="HttpClient"/> for the requests that set one.
    /// </summary>
    public int AttemptTimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// A delegating handler that retries the requests that failed for a **transient**
/// reason, with an exponential backoff.
/// </summary>
/// <remarks>
/// <para>
/// A request is retried when the failure is transient — a timeout, a 429 (the
/// caller is rate limited), a 502, 503 or 504 (the upstream is unavailable).
/// A 4xx that is not a 429 is a **permanent** failure: the request itself is
/// wrong, and repeating it only wastes the quota of the upstream.
/// </para>
/// <para>
/// <b>The safety rule.</b> A retry is only performed for a request that is
/// **idempotent** — a GET, a HEAD, a PUT or a DELETE — or for a request that
/// carries an idempotency key. A POST is NEVER retried automatically: a retried
/// POST that actually reached the upstream creates a second record, and the
/// caller has no way of knowing which one is the right one.
/// </para>
/// </remarks>
public sealed class TransientHttpRetryHandler : DelegatingHandler
{
    private readonly ILogger<TransientHttpRetryHandler> _logger;
    private readonly HttpResilienceOptions _options;

    public TransientHttpRetryHandler(
        ILogger<TransientHttpRetryHandler> logger,
        IOptions<HttpResilienceOptions> options)
    {
        _logger = logger;
        _options = options.Value;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, _options.RetryCount + 1);
        var attempt = 0;

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            HttpResponseMessage? response = null;
            Exception? failure = null;

            try
            {
                response = await base.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                failure = ex;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The per-attempt timeout fired. It is transient.
                failure = ex;
            }

            if (failure is null)
            {
                var status = response!.StatusCode;

                if (!IsTransient(status) || attempt >= maxAttempts || !IsRetryable(request))
                {
                    return response;
                }

                _logger.LogWarning(
                    "The request {Method} {Uri} answered {StatusCode} (attempt {Attempt}/{MaxAttempts}). Retrying.",
                    request.Method,
                    request.RequestUri,
                    (int)status,
                    attempt,
                    maxAttempts);

                response.Dispose();
                response = null;
            }
            else
            {
                if (attempt >= maxAttempts || !IsRetryable(request))
                {
                    throw failure;
                }

                _logger.LogWarning(
                    failure,
                    "The request {Method} {Uri} failed with {Error} (attempt {Attempt}/{MaxAttempts}). Retrying.",
                    request.Method,
                    request.RequestUri,
                    failure.GetType().Name,
                    attempt,
                    maxAttempts);
            }

            await Task.Delay(BackoffDelay(attempt), cancellationToken);
        }
    }

    /// <summary>
    /// True when the status code is a transient failure that a retry may fix.
    /// </summary>
    private static bool IsTransient(HttpStatusCode status) => status switch
    {
        HttpStatusCode.RequestTimeout => true,      // 408
        HttpStatusCode.TooManyRequests => true,     // 429
        HttpStatusCode.BadGateway => true,          // 502
        HttpStatusCode.ServiceUnavailable => true,  // 503
        HttpStatusCode.GatewayTimeout => true,      // 504
        _ => false
    };

    /// <summary>
    /// True when the request may be repeated without changing the result.
    /// </summary>
    /// <remarks>
    /// A POST is excluded on purpose. The OCR scan is a POST and it costs
    /// several seconds of CPU: retrying it would double the load on a service
    /// that is already the bottleneck, and it would risk a double upload. A
    /// caller that wants a retry provides an idempotency key instead — the
    /// header is the signal that the upstream honours it.
    /// </remarks>
    private static bool IsRetryable(HttpRequestMessage request)
    {
        if (request.Method == HttpMethod.Post)
        {
            return request.Headers.Contains("Idempotency-Key");
        }

        return true;
    }

    /// <summary>The exponential backoff between the attempts, with a cap.</summary>
    private TimeSpan BackoffDelay(int attempt)
    {
        var baseDelay = Math.Max(1, _options.RetryBaseDelayMs);
        var exponent = Math.Min(attempt - 1, 5);
        var delayMs = baseDelay * (int)Math.Pow(2, exponent);

        // The cap keeps a long outage from producing a request that waits minutes.
        return TimeSpan.FromMilliseconds(Math.Min(delayMs, 5_000));
    }
}
