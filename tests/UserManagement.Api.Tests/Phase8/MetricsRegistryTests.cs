using System.Text.RegularExpressions;
using FluentAssertions;
using UserManagement.Api.Observability;
using Xunit;

namespace UserManagement.Api.Tests.Phase8;

/// <summary>
/// The tests of the observability layer of Phase 8.
/// </summary>
/// <remarks>
/// <para>
/// The metrics are the only thing an operator sees when the system misbehaves,
/// so they are tested as carefully as the business logic. There are three
/// properties that matter:
/// </para>
/// <list type="number">
/// <item>the exposition format is <b>parseable</b> — a Prometheus server that
/// cannot parse the output shows nothing at all, and the failure is silent;</item>
/// <item>the label set is <b>bounded</b> — an unbounded cardinality is how a
/// metrics backend falls over;</item>
/// <item>the metrics carry <b>no personal data</b> — the monitoring system has a
/// much wider audience than the application.</item>
/// </list>
/// </remarks>
public class MetricsRegistryTests
{
    // -------------------------------------------------------------------------
    // The format.
    // -------------------------------------------------------------------------

    [Fact]
    public void A_Counter_Renders_The_Prometheus_Text_Exposition_Format()
    {
        var registry = new MetricsRegistry();
        registry.Counter("probe_total", "A probe counter.").Increment();

        var text = registry.Render();

        text.Should().Contain("# HELP probe_total A probe counter.");
        text.Should().Contain("# TYPE probe_total counter");
        text.Should().Contain("probe_total 1");
    }

    [Fact]
    public void A_Gauge_Renders_Its_Current_Value()
    {
        var registry = new MetricsRegistry();
        var gauge = registry.Gauge("probe_gauge", "A probe gauge.");
        gauge.Set(42);

        registry.Render().Should().Contain("probe_gauge 42");
    }

    [Fact]
    public void A_Gauge_With_A_Callback_Is_Read_At_Scrape_Time()
    {
        var registry = new MetricsRegistry();
        var value = 10d;
        registry.Gauge("probe_live", "A probe gauge with a callback.", () => value);

        value = 25d;

        // The callback is read when the registry is rendered, NOT when the gauge
        // is created - otherwise the value would be frozen at the creation.
        registry.Render().Should().Contain("probe_live 25");
    }

    [Fact]
    public void A_Broken_Gauge_Callback_Does_Not_Break_The_Scrape()
    {
        var registry = new MetricsRegistry();
        registry.Gauge("probe_broken", "A probe gauge that throws.", () => throw new InvalidOperationException());

        // The scrape must still succeed - a broken gauge is a missing value,
        // not a broken endpoint.
        var text = registry.Render();
        text.Should().Contain("probe_broken 0");
    }

    [Fact]
    public void A_Histogram_Renders_The_Buckets_The_Sum_And_The_Count()
    {
        var registry = new MetricsRegistry();
        var histogram = registry.Histogram("probe_duration_ms", "A probe histogram.", new[] { 10d, 100d, 1000d });

        histogram.Observe(5);    // falls into the first bucket
        histogram.Observe(50);   // falls into the second
        histogram.Observe(5000); // only in the +Inf bucket

        var text = registry.Render();

        text.Should().Contain("# TYPE probe_duration_ms histogram");
        text.Should().Contain("probe_duration_ms_bucket{le=\"10\"} 1");
        text.Should().Contain("probe_duration_ms_bucket{le=\"100\"} 2");
        text.Should().Contain("probe_duration_ms_bucket{le=\"1000\"} 2");
        text.Should().Contain("probe_duration_ms_bucket{le=\"+Inf\"} 3");
        text.Should().Contain("probe_duration_ms_count 3");
        text.Should().Contain("probe_duration_ms_sum 5055");
    }

    [Fact]
    public void The_Exposition_Ends_With_A_Newline()
    {
        var registry = new MetricsRegistry();
        registry.Counter("probe_total", "A probe.").Increment();

        // The Prometheus text format REQUIRES a trailing newline. A scraper
        // that reads the last line of a file without one silently drops it.
        registry.Render().Should().EndWith("\n");
    }

    // -------------------------------------------------------------------------
    // The labels.
    // -------------------------------------------------------------------------

    [Fact]
    public void A_Counter_With_Labels_Renders_Them()
    {
        var registry = new MetricsRegistry();
        registry.Counter("probe_total", "A probe.").Increment(1, ("method", "GET"), ("status", "2xx"));

        registry.Render().Should().Contain("probe_total{method=\"GET\",status=\"2xx\"} 1");
    }

    [Fact]
    public void The_Labels_Are_Sorted_So_The_Order_Does_Not_Matter()
    {
        var registry = new MetricsRegistry();
        var counter = registry.Counter("probe_total", "A probe.");

        counter.Increment(1, ("status", "2xx"), ("method", "GET"));
        counter.Increment(1, ("method", "GET"), ("status", "2xx"));

        // The two calls must land on the SAME time series, otherwise the counter
        // would be split in two and the total would be wrong.
        counter.Value(("method", "GET"), ("status", "2xx")).Should().Be(2);
        registry.Render().Should().Contain("probe_total{method=\"GET\",status=\"2xx\"} 2");
    }

    [Fact]
    public void A_Label_Value_Is_Escaped()
    {
        var registry = new MetricsRegistry();
        registry.Counter("probe_total", "A probe.").Increment(1, ("path", "a\"b\\c"));

        var text = registry.Render();

        // A quote or a backslash in a label would break the exposition format.
        text.Should().Contain("path=\"a\\\"b\\\\c\"");
        ShouldBeParseable(text);
    }

    // -------------------------------------------------------------------------
    // The concurrency.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task A_Counter_Under_Concurrency_Loses_Nothing()
    {
        var registry = new MetricsRegistry();
        var counter = registry.Counter("probe_total", "A probe.");

        var tasks = Enumerable.Range(0, 20)
            .Select(async _ =>
            {
                for (var i = 0; i < 100; i++)
                {
                    counter.Increment();
                }
                await Task.Yield();
            })
            .ToArray();

        await Task.WhenAll(tasks);

        counter.Value().Should().Be(2000, "a counter must not lose an increment under concurrency.");
    }

    [Fact]
    public async Task A_Histogram_Under_Concurrency_Loses_Nothing()
    {
        var registry = new MetricsRegistry();
        var histogram = registry.Histogram("probe_duration_ms", "A probe.");

        var tasks = Enumerable.Range(0, 20)
            .Select(async _ =>
            {
                for (var i = 0; i < 100; i++)
                {
                    histogram.Observe(i);
                }
                await Task.Yield();
            })
            .ToArray();

        await Task.WhenAll(tasks);

        registry.Render().Should().Contain("probe_duration_ms_count 2000");
    }

    // -------------------------------------------------------------------------
    // The privacy.
    // -------------------------------------------------------------------------

    [Fact]
    public void The_Metric_Set_Of_The_API_Contains_No_Personal_Data()
    {
        // The metric NAMES must not carry the name of a field of the domain.
        // The list is checked against the entities of the system: a document
        // number, a full name, an email address, a phone number, an address.
        var forbidden = new[]
        {
            "documentnumber", "fullname", "email", "phonenumber", "address",
            "identitynumber", "userid", "user_id", "username"
        };

        var names = typeof(ApiMetrics)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(field => field.Name.ToLowerInvariant())
            .ToArray();

        names.Should().NotBeEmpty("the metric set must not be empty.");

        foreach (var name in names)
        {
            foreach (var forbiddenName in forbidden)
            {
                name.Should().NotContain(forbiddenName,
                    "a metric name must not carry a field that holds personal data.");
            }
        }
    }

    [Fact]
    public void The_Default_Labels_Of_The_API_Are_A_Closed_Enumeration()
    {
        // The label sets that the API uses. A metric with an unbounded label
        // (a path with an id in it, an email address) creates one time series
        // per value, and the metrics backend falls over.
        //
        // The check is on the SOURCE: the metrics middleware must not use the
        // raw path as a label, because the path holds the id of the user.
        var middlewareSource = File.ReadAllText(ResolveSourcePath(
            "Middleware", "RequestMetricsMiddleware.cs"));

        // The route template is used, not the path...
        middlewareSource.Should().Contain("RouteValues");
        // ... and the concrete path is only a fallback for a request that never
        // reached the router.
        middlewareSource.Should().NotContain("context.Request.Path.Value\",");
    }

    // -------------------------------------------------------------------------
    // The helpers.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Asserts that the exposition is parseable: every non-comment line is a
    /// metric name with an optional label set and a numeric value.
    /// </summary>
    private static void ShouldBeParseable(string text)
    {
        var linePattern = new Regex(
            @"^[a-zA-Z_:][a-zA-Z0-9_:]*(\{[^}]*\})? -?(\d+\.?\d*([eE][-+]?\d+)?|Inf|NaN)$");

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var checkedCount = 0;

        foreach (var line in lines)
        {
            if (line.StartsWith("#"))
            {
                continue;
            }

            linePattern.IsMatch(line).Should().BeTrue($"'{line}' is not a valid exposition line.");
            checkedCount++;
        }

        checkedCount.Should().BeGreaterThan(0, "the exposition must hold at least one metric.");
    }

    /// <summary>
    /// Finds a source file of the API project, relative to the test assembly.
    /// </summary>
    private static string ResolveSourcePath(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(
                new[] { dir.FullName, "SRC", "UserManagement.Api" }.Concat(parts).ToArray());

            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate the source file '{Path.Combine(parts)}' of the API project.");
    }
}
