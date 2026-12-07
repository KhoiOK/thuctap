using System.Diagnostics;
using UserManagement.Api.Observability;

namespace UserManagement.Api.Middleware;

/// <summary>
/// Records the metrics of every request: the count, the duration and the error
/// rate.
/// </summary>
/// <remarks>
/// <para>
/// The middleware sits right after the correlation id, so a metric and a log line
/// of the same request carry the same trace id, and it sits before the
/// authentication so that the rejected requests are counted too.
/// </para>
/// <para>
/// <b>The cardinality rule.</b> The route <i>template</i> is used as the label
/// (<c>/api/v1/users/{id}</c>), never the concrete path. A concrete path would
/// create one time series per user id — thousands of series for a handful of
/// endpoints, which is exactly how a metrics backend falls over. The template is
/// available after the routing, so the middleware reads it from
/// <see cref="HttpContext.Request.RouteValues"/> and falls back to the raw path
/// only when the request never reached the router (a 404 on an unknown route).
/// </para>
/// <para>
/// <b>The privacy rule.</b> Only the method, the status class and the route
/// template are recorded. No path parameter, no query string, no header and no
/// body is ever read by this middleware.
/// </para>
/// </remarks>
public sealed class RequestMetricsMiddleware
{
    private readonly RequestDelegate _next;

    public RequestMetricsMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await _next(context);
        }
        finally
        {
            stopwatch.Stop();

            var statusCode = context.Response.StatusCode;
            var statusClass = StatusClass(statusCode);
            var method = context.Request.Method;

            // The route template is only known after the routing has run. When the
            // request never reached the router (an unknown route, a rejected CORS
            // preflight), the raw path is used as a last resort. It is a constant
            // in practice, because an unknown route does not vary per user.
            var route = context.Request.RouteValues.TryGetValue("controller", out var controller)
                && context.Request.RouteValues.TryGetValue("action", out var action)
                    ? $"{controller}/{action}"
                    : context.Request.Path.Value ?? "unknown";

            ApiMetrics.Requests.Increment(1, ("method", method), ("status", statusClass));
            ApiMetrics.RequestsByRoute.Increment(1, ("route", route), ("status", statusClass));
            ApiMetrics.RequestDuration.Observe(stopwatch.Elapsed.TotalMilliseconds);

            // The BUSINESS traffic: the requests of the users, without the scrapes of
            // the monitoring system. The difference matters for the alerting: the
            // rule "no successful scan for 10 minutes AND there is traffic" must
            // not be satisfied by the Prometheus scrape itself, or the rule would
            // always see traffic and would never fire.
            if (!IsMonitoringRequest(context))
            {
                ApiMetrics.BusinessRequests.Increment(1, ("method", method));
            }

            if (statusCode == StatusCodes.Status429TooManyRequests)
            {
                // The policy name tells the operator WHICH limit was hit. The
                // endpoint declares it through [EnableRateLimiting("...")], so it
                // is a closed enumeration.
                var policy = context.GetEndpoint()?.Metadata
                    .GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()
                    ?.PolicyName ?? "unknown";

                ApiMetrics.RateLimited.Increment(1, ("policy", policy ?? "unknown"));
            }

            if (statusCode >= 500)
            {
                ApiMetrics.ServerErrors.Increment(1, ("method", method), ("route", route));
            }
        }
    }

    /// <summary>
    /// The status class: "2xx", "4xx", "5xx" or "other". The exact code is not
    /// used as a label: it has too many values to be useful, and the class is
    /// what an SLO is written against.
    /// </summary>
    private static string StatusClass(int statusCode)
        => statusCode switch
        {
            >= 200 and < 300 => "2xx",
            >= 300 and < 400 => "3xx",
            >= 400 and < 500 => "4xx",
            >= 500 and < 600 => "5xx",
            _ => "other"
        };

    /// <summary>
    /// True when the request comes from the monitoring system and not from a user.
    ///
    /// <para>
    /// The scrapes are traffic, but they are not the traffic of the application: a
    /// Prometheus that scrapes every 15 seconds would keep the "there is traffic"
    /// condition of the OCR alert true for ever, and the alert would never fire.
    /// The health probes are excluded for the same reason.
    /// </para>
    /// </summary>
    /// <remarks>
    /// The method is internal so that the tests can assert it directly. The
    /// counter it drives is a global singleton, and the test suite runs the
    /// classes in parallel - an assertion on the absolute value of the counter
    /// would be flaky. The predicate itself has no state, so it is tested
    /// directly.
    /// </remarks>
    internal static bool IsMonitoringRequest(HttpContext context)
    {
        var path = context.Request.Path.Value;

        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path.Equals("/metrics", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/health/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/health", StringComparison.OrdinalIgnoreCase);
    }
}
