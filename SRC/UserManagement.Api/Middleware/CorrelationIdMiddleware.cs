using System.Diagnostics;

namespace UserManagement.Api.Middleware;

/// <summary>
/// Middleware that gives every request a **correlation id** and puts it into the
/// logging scope, so a log line can always be tied back to the request that
/// produced it.
/// </summary>
/// <remarks>
/// <para>
/// The id is taken from the <c>X-Request-Id</c> header when the client sends
/// one — a caller that already has a trace id (a front end, an API gateway, a
/// load balancer) keeps its own. When the header is missing or malformed, the
/// id is generated.
/// </para>
/// <para>
/// The id is:
/// </para>
/// <list type="bullet">
/// <item>written into the response header, so the client can report it when
/// something goes wrong;</item>
/// <item>put into <see cref="HttpContext.TraceIdentifier"/>, so the
/// <c>traceId</c> of the ProblemDetails body is the same value;</item>
/// <item>added to the logging scope, so every log line of the request carries
/// it without the code having to pass it around.</item>
/// </list>
/// <para>
/// The value is validated: it is echoed back in a response header, so a
/// caller must not be able to inject arbitrary content into it (a header
/// injection or a log forging). Only letters, digits, dashes and underscores
/// are accepted, and the length is bounded.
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

        // The trace identifier is what the ProblemDetails body and the audit
        // trail use, so they all point at the same value.
        context.TraceIdentifier = correlationId;

        // The response header lets the client quote the id in a bug report. It
        // is set before the pipeline runs, so it is on the response even when
        // the request fails in a later middleware.
        context.Response.Headers[HeaderName] = correlationId;

        // The header is written AGAIN when the response starts, so a downstream
        // middleware that overwrote it cannot hide the correlation id.
        context.Response.OnStarting(static state =>
        {
            var ctx = (HttpContext)state;
            ctx.Response.Headers[HeaderName] = ctx.TraceIdentifier;
            return Task.CompletedTask;
        }, context);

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

        if (IsValid(incoming))
        {
            return incoming;
        }

        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// True when the value is safe to echo back in a response header and to put
    /// into a log line.
    /// </summary>
    /// <remarks>
    /// Only letters, digits, dashes and underscores are accepted. That rules out
    /// the characters that would allow a header injection (CR, LF) or a log
    /// forging (a space would split the line, a quote would break the format).
    /// </remarks>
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
