using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using UserManagement.Api.Tests.Infrastructure;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Api.Tests.Phase8;

/// <summary>
/// The tests of the endpoints an operator and a deployment platform depend on:
/// the metrics endpoint and the two health probes.
/// </summary>
/// <remarks>
/// These tests are the contract between the application and the monitoring
/// infrastructure. If the <c>/metrics</c> endpoint stops answering, or starts
/// answering with something a Prometheus server cannot parse, the monitoring
/// goes dark — and a monitoring that is silently dead is worse than no
/// monitoring at all, because it looks like everything is fine.
/// </remarks>
public class ObservabilityEndpointTests : IClassFixture<TestApiFactory>
{
    private readonly TestApiFactory _factory;

    public ObservabilityEndpointTests(TestApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Is_Anonymous()
    {
        // A scraper has no session. If the endpoint required a token, the
        // monitoring would need a login - and it would silently stop working
        // the day the token expired.
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/metrics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Answers_With_The_Prometheus_Content_Type()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/metrics");

        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        response.Content.Headers.ContentType?.CharSet.Should().Be("utf-8");
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Answers_With_A_Parseable_Exposition()
    {
        var client = _factory.CreateClient();
        var text = await client.GetStringAsync("/metrics");

        // Every non-comment line must be a metric name with an optional label
        // set and a numeric value.
        var linePattern = new Regex(
            @"^[a-zA-Z_:][a-zA-Z0-9_:]*(\{[^}]*\})? -?(\d+\.?\d*([eE][-+]?\d+)?|Inf|NaN)$");

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var metricLines = lines.Where(line => !line.StartsWith("#")).ToArray();

        metricLines.Should().NotBeEmpty("the exposition must hold at least one metric.");

        foreach (var line in metricLines)
        {
            linePattern.IsMatch(line).Should().BeTrue(
                $"'{line}' is not a valid Prometheus exposition line.");
        }
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Exposes_The_Metrics_Of_The_Plan()
    {
        var client = _factory.CreateClient();
        var text = await client.GetStringAsync("/metrics");

        // The plan of Phase 8 (§ Observability) names these metrics:
        // the request duration, the OCR duration, the OCR queue length, the RAM
        // and the CPU, the error rate and the MongoDB connectivity.
        text.Should().Contain("api_request_duration_milliseconds");
        text.Should().Contain("api_ocr_scan_duration_milliseconds");
        text.Should().Contain("api_ocr_queue_length");
        text.Should().Contain("api_process_memory_bytes");
        text.Should().Contain("api_process_cpu_seconds_total");
        text.Should().Contain("api_server_errors_total");
        text.Should().Contain("api_mongodb_up");
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Counts_The_Requests_That_Went_Through_It()
    {
        var client = _factory.CreateClient();

        // The counter of the requests is incremented by the metrics middleware.
        // The scrape itself is a request, so the counter must have moved.
        var before = await ReadCounterAsync(client, "api_requests_total");
        await client.GetAsync("/health/live");
        var after = await ReadCounterAsync(client, "api_requests_total");

        after.Should().BeGreaterThan(before,
            "every request must be counted, whatever its status code.");
    }

    [Fact]
    public async Task The_Metrics_Endpoint_Holds_No_Personal_Data()
    {
        var client = _factory.CreateClient();

        // A request with a path that holds an id, and a header that holds a
        // token. Neither may appear in the exposition.
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/users/11111111-2222-3333-4444-555555555555");
        request.Headers.Add("Authorization", "Bearer a-secret-token-value");
        await client.SendAsync(request);

        var text = await client.GetStringAsync("/metrics");

        text.Should().NotContain("11111111-2222-3333-4444-555555555555",
            "the id of a user must never enter a metric.");
        text.Should().NotContain("a-secret-token-value",
            "a token must never enter a metric.");
    }

    [Fact]
    public async Task The_Liveness_Endpoint_Answers_Without_Any_Dependency()
    {
        // The liveness probe must answer even when MongoDB is down: it answers
        // "the process is alive". A liveness probe that fails when a dependency
        // fails makes the orchestrator restart a healthy process in a loop.
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_Readiness_Endpoint_Answers_With_A_Status()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health/ready");

        // 503 when MongoDB is unreachable or a required index is missing, 200
        // otherwise. It must ALWAYS answer - never 401, never a timeout.
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
    }

    /// <summary>
    /// Reads the total value of a counter from the exposition. The counters that
    /// carry labels are summed over their label sets.
    /// </summary>
    private static async Task<double> ReadCounterAsync(HttpClient client, string name)
    {
        var text = await client.GetStringAsync("/metrics");
        var total = 0d;

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("#"))
            {
                continue;
            }

            var withoutLabels = line.Substring(0, line.IndexOf('{') >= 0 ? line.IndexOf('{') : line.IndexOf(' '));
            if (withoutLabels != name)
            {
                continue;
            }

            var valuePart = line[(line.LastIndexOf(' ') + 1)..];
            if (double.TryParse(valuePart, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                total += value;
            }
        }

        return total;
    }
}
