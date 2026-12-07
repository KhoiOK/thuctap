using System.Diagnostics;

namespace UserManagement.Web.Middleware;

/// <summary>
/// Gives every request of the Web tier a **correlation id** and forwards it to
/// the API, so a trace spans the whole system.
/// </summary>
/// <remarks>
/// <para>
/// The Web tier is the entry point of a user action. The action then calls the
/// API, which calls the OCR service and Cloudinary. Without a shared id, a
/// slow OCR scan that the user reported is impossible to find in the log of the
/// API — the two sides only share the timestamp, and the timestamp is not an
/// identifier.
/// </para>
/// <para>
/// The id is taken from the <c>X-Request-Id</c> header when the client sends
/// one, and generated otherwise. It is validated before it is echoed back into
/// a response header: a header injection (CR, LF) or a log forging (a space, a
/// quote) must not be possible through a value the client controls.
/// </para>
/// <para>
/// The value is written into <see cref="HttpContext.TraceIdentifier"/> and into
/// the logging scope, so it appears on every log line of the request without
/// the code having to pass it around.
/// </para>
/// </remarks>
public sealed class CorrelationIdMiddleware
{
    /// <summary>The name of the header that carries the correlation id.</summary>
    public const string HeaderName = "X-Request-Id";

    /// <summary>The longest accepted correlation id. Longer values are replaced.</summary>
    private const int MaxLength = 128;

    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = ResolveCorrelationId(context);

        context.TraceIdentifier = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        using (_logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId,
            ["RequestId"] = correlationId
        }))
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await _next(context);
            }
            finally
            {
                stopwatch.Stop();
                _logger.Log(
                    context.Response.StatusCode >= 500 ? LogLevel.Error : LogLevel.Information,
                    "{Method} {Path} answered {StatusCode} in {ElapsedMs} ms",
                    context.Request.Method,
                    context.Request.Path.Value,
                    context.Response.StatusCode,
                    stopwatch.ElapsedMilliseconds);
            }
        }
    }

    /// <summary>
    /// Returns the correlation id of the request: the one of the client when it is
    /// valid, a new one otherwise.
    /// </summary>
    private static string ResolveCorrelationId(HttpContext context)
    {
        var incoming = context.Request.Headers[HeaderName].ToString();

        return IsValid(incoming) ? incoming : Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// True when the value is safe to echo back in a response header and to put
    /// into a log line. Only letters, digits, dashes and underscores are
    /// accepted.
    /// </summary>
    private static bool IsValid(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            var isAllowed = character is (>= 'a' and <= 'z')
                or (>= 'A' and <= 'Z')
                or (>= '0' and <= '9')
                or '-'
                or '_';

            if (!isAllowed)
            {
                return false;
            }
        }

        return true;
    }
}
