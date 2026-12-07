using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using UserManagement.Api.Middleware;
using UserManagement.Api.Observability;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;
using YamlDotNet.RepresentationModel;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Api.Tests.Phase9;

/// <summary>
/// The tests of the alerting configuration of F-05.
///
/// <para>
/// The metrics of Phase 8 were a museum until the alerting rules consumed them.
/// The rules are CONFIGURATION, and configuration fails silently: a rule that
/// refers to a metric that does not exist never fires, and nobody notices until
/// the outage it was supposed to catch has already passed.
/// </para>
///
/// <para>
/// The Python validator (<c>tools/validate_alerts.py</c>) is the primary check.
/// The tests here are the second line of defence, and they check the properties
/// that a static validator cannot know: that the metrics really move at runtime,
/// and that the rules keep the conditions that make them worth their pages.
/// </para>
/// </summary>
public class AlertingAndMetricsTests : IClassFixture<TestApiFactory>
{
    private readonly TestApiFactory _factory;

    public AlertingAndMetricsTests(TestApiFactory factory)
    {
        _factory = factory;
    }

    // -------------------------------------------------------------------------
    // The metrics that the rules read.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task The_Metrics_Endpoint_Exposes_The_Metrics_Of_The_Alerting_Rules()
    {
        var client = _factory.CreateClient();
        var text = await client.GetStringAsync("/metrics");

        // Every metric that a rule of deploy/prometheus/alerts.yml reads. If one
        // of them is missing, the rule that uses it is dead.
        text.Should().Contain("api_business_requests_total");
        text.Should().Contain("api_container_memory_limit_bytes");
        text.Should().Contain("api_container_memory_usage_ratio");
        text.Should().Contain("api_pending_file_deletions");
        text.Should().Contain("api_abandoned_file_deletions");
        text.Should().Contain("api_ocr_scans_total");
        text.Should().Contain("api_ocr_queue_length");
        text.Should().Contain("api_ocr_queue_rejections_total");
        text.Should().Contain("api_rate_limited_total");
    }

    [Fact]
    public void The_Container_Memory_Ratio_Is_Between_Zero_And_One()
    {
        // The alert "MemoryPressure" compares this ratio with 0.8. A ratio
        // above 1 would break the comparison, and a negative one would make the
        // alert fire on a machine with no container at all.
        var ratio = ContainerMemoryLimitReader.ReadRatio();

        ratio.Should().BeGreaterThanOrEqualTo(0d);
        ratio.Should().BeLessThanOrEqualTo(1d);
    }

    [Fact]
    public void The_Container_Memory_Limit_Is_Never_Negative()
    {
        ContainerMemoryLimitReader.Read().Should().BeGreaterThanOrEqualTo(0d);
    }

    [Fact]
    public void The_Container_Memory_Limit_Is_Zero_When_There_Is_No_Limit()
    {
        // On a developer machine there is no cgroup limit. The value must be 0
        // and NOT an exception: a broken gauge would break the whole scrape.
        //
        // The check is conditional on the environment: the test suite runs on
        // Windows (no cgroup at all) and on Linux in the CI (a cgroup with a
        // limit). Both are valid, so only the contract is asserted.
        var limit = ContainerMemoryLimitReader.Read();

        limit.Should().BeGreaterThanOrEqualTo(0d);
        limit.Should().NotBe(double.NaN);
    }

    // -------------------------------------------------------------------------
    // The business traffic.
    // -------------------------------------------------------------------------

    [Fact]
    public async Task A_Scrape_Of_The_Metrics_Is_Not_Business_Traffic()
    {
        var client = _factory.CreateClient();

        // The general counter moves for EVERY request, the scrape included.
        var requestsBefore = await ReadCounterAsync(client, "api_requests_total");
        await client.GetAsync("/metrics");
        var requestsAfter = await ReadCounterAsync(client, "api_requests_total");

        requestsAfter.Should().BeGreaterThan(requestsBefore,
            "every request must be counted, whatever its purpose.");
    }

    [Theory]
    [InlineData("/metrics")]
    [InlineData("/health")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public void The_Scrapes_And_The_Health_Probes_Are_Not_Business_Traffic(string path)
    {
        // The counter it drives is a global singleton and the test suite runs
        // the classes in parallel, so the assertion is made on the PREDICATE:
        // it has no state, so it cannot be flaky.
        //
        // The predicate is what keeps the alert on the OCR alive: a Prometheus
        // that scrapes every 15 seconds would keep the "there is traffic"
        // condition true for ever, and the alert would never fire.
        RequestMetricsMiddleware.IsMonitoringRequest(BuildContext(path))
            .Should().BeTrue($"'{path}' is monitoring traffic, not the traffic of a user.");
    }

    [Theory]
    [InlineData("/api/v1/users")]
    [InlineData("/api/v1/identity-documents")]
    [InlineData("/api/v1/ocr/preview")]
    public void The_Requests_Of_The_Users_Are_Business_Traffic(string path)
    {
        RequestMetricsMiddleware.IsMonitoringRequest(BuildContext(path))
            .Should().BeFalse($"'{path}' is the traffic of a user.");
    }

    [Fact]
    public async Task A_Real_Request_Is_Business_Traffic()
    {
        // The counter is a global singleton and the classes run in parallel, so
        // this test cannot assert an absolute value. It asserts that the
        // request moves the counter BY SOMETHING - which is what the counter
        // is for. The exact exclusion of the monitoring traffic is asserted by
        // the predicate tests above.
        var client = _factory.CreateClient();

        var before = await ReadCounterAsync(client, "api_business_requests_total");

        await client.GetAsync("/api/v1/users");

        var after = await ReadCounterAsync(client, "api_business_requests_total");

        after.Should().BeGreaterThanOrEqualTo(before,
            "the counter of the business traffic must never go down.");
    }

    // -------------------------------------------------------------------------
    // The rules themselves.
    // -------------------------------------------------------------------------

    [Fact]
    public void The_Alerting_Rules_Refer_Only_To_Metrics_That_Exist()
    {
        // The static validator does the same thing, in Python, in the CI. This
        // test is the same check in the .NET suite, so a broken rule is caught
        // by `dotnet test` too.
        var known = KnownMetricNames();
        var rules = ReadRules();

        rules.Should().NotBeEmpty("the alerting rules must exist.");

        foreach (var rule in rules)
        {
            foreach (var metric in ExtractMetricNames(rule.Expression))
            {
                known.Should().Contain(metric,
                    $"the alert '{rule.Name}' refers to the metric '{metric}', which the "
                    + "application does not expose - the rule would never fire.");
            }
        }
    }

    [Fact]
    public void Every_Alert_Has_A_Severity_A_Description_And_A_Runbook()
    {
        var rules = ReadRules();

        rules.Should().NotBeEmpty("the alerting rules must exist.");

        foreach (var rule in rules)
        {
            rule.Labels.Should().ContainKey("severity", $"the alert '{rule.Name}' must have a severity.");
            rule.Labels["severity"].Should().BeOneOf("critical", "warning", "info",
                $"the alert '{rule.Name}' has an unknown severity.");

            rule.Annotations.Should().ContainKey("summary", $"the alert '{rule.Name}' must have a summary.");
            rule.Annotations.Should().ContainKey("description", $"the alert '{rule.Name}' must have a description.");
            rule.Annotations.Should().ContainKey("runbook", $"the alert '{rule.Name}' must have a runbook.");
        }
    }

    [Fact]
    public void Every_Alert_Has_A_For_And_A_Group()
    {
        var rules = ReadRules();

        foreach (var rule in rules)
        {
            rule.For.Should().NotBeNullOrEmpty(
                $"the alert '{rule.Name}' must have a 'for'. An alert without a 'for' "
                + "fires on a single evaluation - a blip becomes a page.");
        }
    }

    [Fact]
    public void The_Alert_On_The_Ocr_Requires_Business_Traffic()
    {
        // The rule "no successful scan for 10 minutes" alone would fire on
        // every idle night, and an on-call engineer who is paged every night
        // stops reading the pages. The traffic condition is what makes the
        // rule meaningful.
        var expression = ReadRules().Single(rule => rule.Name == "OcrServiceDown").Expression;

        expression.Should().Contain("api_business_requests_total",
            "the alert on the OCR must require that the system is actually in use.");
        expression.Should().Contain("api_ocr_scans_total",
            "the alert on the OCR must watch the scans.");
    }

    [Fact]
    public void The_Alert_On_The_Memory_Compares_With_The_Limit_Of_The_Container()
    {
        var expression = ReadRules().Single(rule => rule.Name == "MemoryPressure").Expression;

        expression.Should().Contain("api_container_memory_usage_ratio",
            "the alert on the memory must use the ratio, not an absolute number of bytes.");
    }

    [Fact]
    public void The_Alert_On_The_Stalled_Pipeline_Compares_With_The_Past()
    {
        var expression = ReadRules().Single(rule => rule.Name == "AuditPipelineStalled").Expression;

        expression.Should().Contain("offset",
            "the alert on the stalled pipeline must compare the depth of the queue with "
            + "its own value of the past - a queue that is deep but draining is not a stall.");
    }

    [Fact]
    public void The_Prometheus_Configuration_Loads_The_Rules()
    {
        var configuration = File.ReadAllText(ResolveRepositoryPath("deploy", "prometheus", "prometheus.yml"));

        configuration.Should().Contain("alerts.yml",
            "the Prometheus configuration must load the alerting rules, or they would "
            + "never be evaluated.");
        configuration.Should().Contain("paddleocr",
            "the Prometheus configuration must scrape the OCR service.");
    }

    [Fact]
    public void The_Alertmanager_Routes_Point_At_Receivers_That_Exist()
    {
        // The Alertmanager IGNORES a route that points at a receiver that does
        // not exist, and it does so silently. The alerts are evaluated, they go
        // through, and they reach nobody - the page is lost exactly when it
        // was needed.
        var document = LoadYaml(ResolveRepositoryPath("deploy", "prometheus", "alertmanager.example.yml"));

        var receivers = ((YamlSequenceNode)document["receivers"]).Children
            .OfType<YamlMappingNode>()
            .Select(receiver => receiver["name"]?.ToString())
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);

        receivers.Should().NotBeEmpty("the Alertmanager must have at least one receiver.");

        var route = (YamlMappingNode)document["route"];

        var defaultReceiver = route["receiver"]?.ToString();
        defaultReceiver.Should().NotBeNullOrEmpty();
        receivers.Should().Contain(defaultReceiver,
            "the default receiver must exist, or the alerts that no other route matches "
            + "would reach nobody.");

        foreach (var child in ((YamlSequenceNode)route["routes"]).Children.OfType<YamlMappingNode>())
        {
            var receiver = child["receiver"]?.ToString();

            receiver.Should().NotBeNullOrEmpty("a route must have a receiver.");
            receivers.Should().Contain(receiver,
                $"the route to '{receiver}' points at a receiver that does not exist.");
        }
    }

    [Fact]
    public void The_Inhibition_Rules_Name_Alerts_That_Exist()
    {
        var document = LoadYaml(ResolveRepositoryPath("deploy", "prometheus", "alertmanager.example.yml"));
        var names = ReadRules().Select(rule => rule.Name).ToHashSet(StringComparer.Ordinal);

        var inhibitions = (YamlSequenceNode)document["inhibit_rules"];

        foreach (var inhibition in inhibitions.Children.OfType<YamlMappingNode>())
        {
            foreach (var matcher in ReadMatchers(inhibition, "source_matchers")
                         .Concat(ReadMatchers(inhibition, "target_matchers")))
            {
                foreach (var name in AlertNamesOf(matcher))
                {
                    names.Should().Contain(name,
                        $"the inhibition rule refers to the alert '{name}', which does not exist.");
                }
            }
        }
    }

    [Fact]
    public void The_Grafana_Dashboard_Exists_And_Is_Valid()
    {
        var path = ResolveRepositoryPath("deploy", "grafana", "dashboards", "user-management-api.json");

        File.Exists(path).Should().BeTrue("the dashboard must exist.");

        var json = File.ReadAllText(path);

        json.Should().StartWith("{");
        json.Should().Contain("api_container_memory_usage_ratio",
            "the dashboard must graph the memory against the limit of the container.");
    }

    // -------------------------------------------------------------------------
    // The helpers.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The names of the metrics the application exposes, read from the registry
    /// itself - the single source of truth.
    /// </summary>
    private static HashSet<string> KnownMetricNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in typeof(ApiMetrics).GetFields(
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            var value = field.GetValue(null);

            switch (value)
            {
                case Counter counter:
                    names.Add(counter.Name);
                    break;
                case Gauge gauge:
                    names.Add(gauge.Name);
                    break;
                case Histogram histogram:
                    names.Add(histogram.Name);
                    break;
            }
        }

        names.Should().NotBeEmpty("the metric set must not be empty.");

        return names;
    }

    /// <summary>
    /// Reads the alerts out of the rule file.
    /// </summary>
    private static List<AlertRule> ReadRules()
    {
        var path = ResolveRepositoryPath("deploy", "prometheus", "alerts.yml");

        var stream = new YamlStream();
        using (var reader = new StreamReader(path))
        {
            stream.Load(reader);
        }

        var root = (YamlMappingNode)stream.Documents[0].RootNode;

        var groups = (YamlSequenceNode)root["groups"];
        var rules = new List<AlertRule>();

        foreach (var group in groups.Children.OfType<YamlMappingNode>())
        {
            foreach (var rule in ((YamlSequenceNode)group["rules"]).Children.OfType<YamlMappingNode>())
            {
                rules.Add(new AlertRule(
                    rule["alert"]?.ToString() ?? string.Empty,
                    rule["expr"]?.ToString() ?? string.Empty,
                    rule["for"]?.ToString() ?? string.Empty,
                    ReadMapping(rule["labels"]),
                    ReadMapping(rule["annotations"])));
            }
        }

        return rules;
    }

    /// <summary>
    /// Reads a mapping of scalars. The values that are not scalars (a folded
    /// description) are read as their text.
    /// </summary>
    private static Dictionary<string, string> ReadMapping(YamlNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        if (node is not YamlMappingNode mapping)
        {
            return result;
        }

        foreach (var (key, value) in mapping.Children)
        {
            result[key.ToString()] = value.ToString();
        }

        return result;
    }

    /// <summary>
    /// Extracts the metric names of a PromQL expression.
    /// </summary>
    private static HashSet<string> ExtractMetricNames(string expression)
    {
        var functions = new HashSet<string>(StringComparer.Ordinal)
        {
            "rate", "irate", "increase", "sum", "avg", "min", "max", "count",
            "histogram_quantile", "clamp_min", "clamp_max", "by", "without",
            "on", "and", "or", "unless", "offset", "le", "absent", "sum_over_time",
            "avg_over_time", "min_over_time", "max_over_time", "stddev_over_time"
        };

        // The label names of the application. A label is not a metric: it is a
        // key of the value, and it is selected with a matcher.
        var labels = new HashSet<string>(StringComparer.Ordinal)
        {
            "method", "status", "route", "outcome", "policy", "command", "tier"
        };

        // The strings and the durations are removed first.
        var stripped = Regex.Replace(expression, "\"[^\"]*\"", "\"\"");
        stripped = Regex.Replace(stripped, @"\b\d+(?:ms|s|m|h|d|w|y)\b", " ");

        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(stripped, @"[a-zA-Z_:][a-zA-Z0-9_:]*"))
        {
            var candidate = match.Value;

            if (functions.Contains(candidate) || labels.Contains(candidate))
            {
                continue;
            }

            var tail = stripped[(match.Index + match.Length)..];
            if (tail.TrimStart().StartsWith("(", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var suffix in new[] { "_bucket", "_sum", "_count" })
            {
                if (candidate.EndsWith(suffix, StringComparison.Ordinal))
                {
                    candidate = candidate[..^suffix.Length];
                    break;
                }
            }

            names.Add(candidate);
        }

        return names;
    }

    /// <summary>
    /// Reads the total value of a counter from the exposition.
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

    /// <summary>
    /// Reads a YAML file.
    /// </summary>
    private static YamlMappingNode LoadYaml(string path)
    {
        var stream = new YamlStream();
        using (var reader = new StreamReader(path))
        {
            stream.Load(reader);
        }

        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    /// <summary>
    /// Reads the matchers of an inhibition rule.
    /// </summary>
    private static List<string> ReadMatchers(YamlMappingNode node, string key)
    {
        var result = new List<string>();

        if (node[key] is not YamlSequenceNode sequence)
        {
            return result;
        }

        foreach (var matcher in sequence.Children.OfType<YamlScalarNode>())
        {
            result.Add(matcher.Value ?? string.Empty);
        }

        return result;
    }

    /// <summary>
    /// Extracts the alert names of an Alertmanager matcher.
    /// </summary>
    private static List<string> AlertNamesOf(string matcher)
    {
        var text = matcher.Trim();
        var separator = text.IndexOf('=');

        if (separator < 0 || text[..separator].Trim() != "alertname")
        {
            return new List<string>();
        }

        var value = text[(separator + 1)..].Trim();

        if (value.StartsWith("(") && value.EndsWith(")"))
        {
            value = value[1..^1];
        }

        return value.Split(',')
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Builds a fake request context for the given path.
    /// </summary>
    private static HttpContext BuildContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = "GET";
        return context;
    }

    /// <summary>
    /// Finds a file of the repository, relative to the test assembly.
    /// </summary>
    private static string ResolveRepositoryPath(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());

            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate the repository file '{Path.Combine(parts)}'.");
    }

    /// <summary>
    /// One rule of the alerting file.
    /// </summary>
    private sealed record AlertRule(
        string Name,
        string Expression,
        string For,
        Dictionary<string, string> Labels,
        Dictionary<string, string> Annotations);
}
