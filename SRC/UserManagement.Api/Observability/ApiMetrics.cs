using System.Diagnostics;

namespace UserManagement.Api.Observability;

/// <summary>
/// The metric set of the API, in one place.
/// </summary>
/// <remarks>
/// <para>
/// Every metric here is listed in the plan of Phase 8 (§ Observability):
/// the request duration, the OCR processing duration, the OCR queue length, the
/// RAM usage, the CPU usage, the error rate and the MongoDB connectivity.
/// </para>
/// <para>
/// <b>The privacy rule.</b> A metric may carry a <i>shape</i> — a method, a status
/// code, an outcome — but never an <i>identity</i>. No document number, no full
/// name, no email address, no file path and no user id ever enters a metric
/// label. The monitoring system has a much wider audience than the application,
/// so anything written there is effectively public inside the organisation.
/// </para>
/// </remarks>
public static class ApiMetrics
{
    private static readonly MetricsRegistry Registry = MetricsRegistry.Instance;

    // ---------------------------------------------------------------------------
    // The HTTP traffic.
    // ---------------------------------------------------------------------------

    /// <summary>The number of requests, by method and by status code class.</summary>
    public static readonly Counter Requests = Registry.Counter(
        "api_requests_total",
        "Total number of HTTP requests handled, by method and by status class.");

    /// <summary>The number of requests that failed with a 5xx.</summary>
    public static readonly Counter ServerErrors = Registry.Counter(
        "api_server_errors_total",
        "Total number of HTTP requests that answered with a 5xx status code.");

    /// <summary>
    /// The duration of a request, in milliseconds. The label is the route TEMPLATE
    /// (<c>/api/v1/users/{id}</c>), never the concrete path: a concrete path would
    /// create one time series per user id and blow the cardinality up.
    /// </summary>
    public static readonly Histogram RequestDuration = Registry.Histogram(
        "api_request_duration_milliseconds",
        "Duration of an HTTP request, in milliseconds.");

    /// <summary>
    /// The number of requests per route template. The label is the template, for
    /// the same cardinality reason as the duration histogram.
    /// </summary>
    public static readonly Counter RequestsByRoute = Registry.Counter(
        "api_requests_by_route_total",
        "Total number of HTTP requests, by route template and by status class.");

    // ---------------------------------------------------------------------------
    // The OCR.
    // ---------------------------------------------------------------------------

    /// <summary>The number of OCR scans, by outcome.</summary>
    public static readonly Counter OcrScans = Registry.Counter(
        "api_ocr_scans_total",
        "Total number of OCR scans issued by the API, by outcome.");

    /// <summary>The duration of one OCR scan, in milliseconds.</summary>
    public static readonly Histogram OcrScanDuration = Registry.Histogram(
        "api_ocr_scan_duration_milliseconds",
        "Duration of one OCR scan, in milliseconds, including the OCR service.");

    /// <summary>
    /// The number of scans that are waiting for the OCR engine right now. This is
    /// the "OCR queue length" of the plan: it is the signal that tells the
    /// operator the service is saturated.
    /// </summary>
    public static readonly Gauge OcrQueueLength = Registry.Gauge(
        "api_ocr_queue_length",
        "Number of OCR scans that are currently in flight.");

    /// <summary>The number of scans that were refused because the queue was full.</summary>
    public static readonly Counter OcrQueueRejections = Registry.Counter(
        "api_ocr_queue_rejections_total",
        "Total number of OCR scans refused because the engine was busy.");

    // ---------------------------------------------------------------------------
    // The dependencies.
    // ---------------------------------------------------------------------------

    /// <summary>The number of MongoDB operations, by outcome.</summary>
    public static readonly Counter MongoOperations = Registry.Counter(
        "api_mongo_operations_total",
        "Total number of MongoDB operations, by outcome.");

    /// <summary>The duration of a MongoDB operation, in milliseconds.</summary>
    public static readonly Histogram MongoDuration = Registry.Histogram(
        "api_mongo_operation_duration_milliseconds",
        "Duration of a MongoDB operation, in milliseconds.");

    /// <summary>
    /// 1 when MongoDB answered the last ping, 0 when it did not. This is the
    /// "MongoDB connectivity" of the plan, in the form a dashboard can graph.
    /// </summary>
    public static readonly Gauge MongoUp = Registry.Gauge(
        "api_mongodb_up",
        "1 when the last MongoDB ping succeeded, 0 when it failed.");

    // ---------------------------------------------------------------------------
    // The process.
    // ---------------------------------------------------------------------------

    /// <summary>The resident memory of the process, in bytes.</summary>
    public static readonly Gauge ProcessMemory = Registry.Gauge(
        "api_process_memory_bytes",
        "Resident memory of the API process, in bytes.",
        () => Process.GetCurrentProcess().WorkingSet64);

    /// <summary>
    /// The CPU time of the process, in seconds. It is a counter in disguise: it
    /// only ever grows, and the rate of growth is the CPU usage.
    /// </summary>
    public static readonly Gauge ProcessCpuSeconds = Registry.Gauge(
        "api_process_cpu_seconds_total",
        "Total CPU time consumed by the API process, in seconds.",
        () =>
        {
            try
            {
                return Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;
            }
            catch (Exception)
            {
                return 0d;
            }
        });

    /// <summary>The number of the threads of the process.</summary>
    public static readonly Gauge ProcessThreads = Registry.Gauge(
        "api_process_threads",
        "Number of the threads of the API process.",
        () => Process.GetCurrentProcess().Threads.Count);

    /// <summary>The uptime of the process, in seconds.</summary>
    public static readonly Gauge ProcessUptime = Registry.Gauge(
        "api_process_uptime_seconds",
        "Uptime of the API process, in seconds.",
        () => (DateTimeOffset.UtcNow - ProcessStart).TotalSeconds);

    /// <summary>The moment the process started. It is the reference of the uptime.</summary>
    private static readonly DateTimeOffset ProcessStart = DateTimeOffset.UtcNow;

    /// <summary>
    /// The number of requests that were rejected by the rate limiter, by policy.
    /// </summary>
    /// <remarks>
    /// The policy name is the one the endpoint declares
    /// (<c>login</c>, <c>api</c>, <c>upload</c>, <c>ocr</c>). It is a closed
    /// enumeration, so the metric has a fixed number of time series.
    /// </remarks>
    public static readonly Counter RateLimited = Registry.Counter(
        "api_rate_limited_total",
        "Total number of HTTP requests rejected by the rate limiter, by policy.");
}
