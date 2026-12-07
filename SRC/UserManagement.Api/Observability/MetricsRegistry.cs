using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace UserManagement.Api.Observability;

/// <summary>
/// A tiny, dependency-free metrics registry that exposes the operational state of
/// the API in the Prometheus text exposition format.
/// </summary>
/// <remarks>
/// <para>
/// The OCR microservice already ships such a registry (see
/// <c>services/paddleocr/app/metrics.py</c>) and it was written for the same
/// reason: pulling in the full Prometheus client would add a dependency to a
/// service that is RAM-constrained, and the metric set of this application is
/// fixed and small. Keeping the two implementations aligned also means an
/// operator reads the two dashboards the same way.
/// </para>
/// <para>
/// <b>Nothing here holds personal data.</b> The labels are a fixed enumeration
/// (<c>method</c>, <c>status</c>, <c>outcome</c>) and the values are numbers. A
/// document number, a name or a file path never enters a metric — an identity
/// number in a metric label is a personal data leak into the monitoring system,
/// which usually has a much wider audience than the application itself.
/// </para>
/// <para>
/// Everything is thread-safe: the request threads, the background jobs and the
/// scrape thread all write to the same registry.
/// </para>
/// </remarks>
public sealed class MetricsRegistry
{
    /// <summary>The registry of the application. It is created at startup and shared.</summary>
    public static readonly MetricsRegistry Instance = new();

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Gauge> _gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Histogram> _histograms = new(StringComparer.Ordinal);

    /// <summary>Returns (and creates on first use) a counter.</summary>
    public Counter Counter(string name, string helpText)
        => _counters.GetOrAdd(name, static (key, tuple) => new Counter(key, tuple.HelpText), (Name: name, HelpText: helpText));

    /// <summary>Returns (and creates on first use) a gauge.</summary>
    /// <param name="callback">
    /// An optional callback that is read at scrape time. It is used for the values
    /// that are owned by somebody else — the OCR queue length, the RSS of the
    /// process — because copying them into a variable would let them drift out of
    /// sync with the real state.
    /// </param>
    public Gauge Gauge(string name, string helpText, Func<double>? callback = null)
        => _gauges.GetOrAdd(
            name,
            static (key, tuple) => new Gauge(key, tuple.HelpText, tuple.Callback),
            (Name: name, HelpText: helpText, Callback: callback));

    /// <summary>Returns (and creates on first use) a histogram.</summary>
    public Histogram Histogram(string name, string helpText, IEnumerable<double>? buckets = null)
        => _histograms.GetOrAdd(
            name,
            static (key, tuple) => new Histogram(key, tuple.HelpText, tuple.Buckets),
            (Name: name, HelpText: helpText, Buckets: buckets));

    /// <summary>
    /// Renders the whole registry in the Prometheus text exposition format.
    /// </summary>
    public string Render()
    {
        var builder = new StringBuilder();

        foreach (var counter in _counters.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            counter.Render(builder);
        }

        foreach (var gauge in _gauges.Values.OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            gauge.Render(builder);
        }

        foreach (var histogram in _histograms.Values.OrderBy(h => h.Name, StringComparer.Ordinal))
        {
            histogram.Render(builder);
        }

        // The format requires a trailing newline.
        builder.Append('\n');
        return builder.ToString();
    }
}

/// <summary>A monotonically increasing counter, partitioned by a fixed set of labels.</summary>
public sealed class Counter
{
    private readonly ConcurrentDictionary<string, double> _values = new(StringComparer.Ordinal);
    private readonly object _writeLock = new();

    internal Counter(string name, string helpText)
    {
        Name = name;
        HelpText = helpText;
    }

    public string Name { get; }

    public string HelpText { get; }

    public void Increment(double amount = 1, params (string Key, string Value)[] labels)
    {
        var key = MetricText.LabelKey(labels);

        // A lock instead of AddOrUpdate: the counter only ever grows, and the
        // lock keeps the increments exact under concurrency.
        lock (_writeLock)
        {
            _values.AddOrUpdate(key, amount, (_, current) => current + amount);
        }
    }

    public double Value(params (string Key, string Value)[] labels)
        => _values.TryGetValue(MetricText.LabelKey(labels), out var value) ? value : 0d;

    internal void Render(StringBuilder builder)
    {
        builder.Append("# HELP ").Append(Name).Append(' ').Append(HelpText).Append('\n');
        builder.Append("# TYPE ").Append(Name).Append(" counter\n");

        var snapshot = _values.ToArray();
        if (snapshot.Length == 0)
        {
            builder.Append(Name).Append(" 0\n");
            return;
        }

        foreach (var (key, value) in snapshot.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            builder.Append(Name).Append(key).Append(' ').Append(MetricText.Format(value)).Append('\n');
        }
    }
}

/// <summary>
/// A value that can go up and down. It is either set by the code, or read from a
/// callback at scrape time.
/// </summary>
public sealed class Gauge
{
    private long _value;
    private readonly Func<double>? _callback;

    internal Gauge(string name, string helpText, Func<double>? callback)
    {
        Name = name;
        HelpText = helpText;
        _callback = callback;
    }

    public string Name { get; }

    public string HelpText { get; }

    public double Value
    {
        get
        {
            if (_callback is not null)
            {
                try
                {
                    return _callback();
                }
                catch (Exception)
                {
                    // A broken gauge must never break the scrape.
                    return 0d;
                }
            }

            return Interlocked.Read(ref _value);
        }
    }

    public void Set(double value) => Interlocked.Exchange(ref _value, (long)value);

    public void Add(double delta) => Interlocked.Add(ref _value, (long)delta);

    internal void Render(StringBuilder builder)
    {
        builder.Append("# HELP ").Append(Name).Append(' ').Append(HelpText).Append('\n');
        builder.Append("# TYPE ").Append(Name).Append(" gauge\n");
        builder.Append(Name).Append(' ').Append(MetricText.Format(Value)).Append('\n');
    }
}

/// <summary>A cumulative histogram with a fixed set of buckets.</summary>
public sealed class Histogram
{
    /// <summary>
    /// The default buckets, in milliseconds. They span the range that was measured
    /// on the reference machine: a warm scan takes a few seconds, a cold one
    /// (the model load is not part of the histogram) about twelve.
    /// </summary>
    public static readonly double[] DefaultBuckets =
    {
        5, 10, 25, 50, 100, 250, 500, 1000, 2000, 4000, 8000, 16000, 32000, 60000
    };

    private readonly double[] _buckets;
    private readonly long[] _counts;
    private readonly object _writeLock = new();
    private double _sum;
    private long _count;

    internal Histogram(string name, string helpText, IEnumerable<double>? buckets)
    {
        Name = name;
        HelpText = helpText;
        _buckets = (buckets ?? DefaultBuckets).OrderBy(b => b).ToArray();
        _counts = new long[_buckets.Length];
    }

    public string Name { get; }

    public string HelpText { get; }

    public void Observe(double value)
    {
        lock (_writeLock)
        {
            _sum += value;
            _count++;
            for (var index = 0; index < _buckets.Length; index++)
            {
                if (value <= _buckets[index])
                {
                    _counts[index]++;
                }
            }
        }
    }

    internal void Render(StringBuilder builder)
    {
        builder.Append("# HELP ").Append(Name).Append(' ').Append(HelpText).Append('\n');
        builder.Append("# TYPE ").Append(Name).Append(" histogram\n");

        double[] buckets;
        long[] counts;
        double sum;
        long count;

        lock (_writeLock)
        {
            buckets = (double[])_buckets.Clone();
            counts = (long[])_counts.Clone();
            sum = _sum;
            count = _count;
        }

        for (var index = 0; index < buckets.Length; index++)
        {
            builder
                .Append(Name)
                .Append("_bucket{le=\"")
                .Append(MetricText.Format(buckets[index]))
                .Append("\"} ")
                .Append(counts[index])
                .Append('\n');
        }

        // The +Inf bucket holds every observation, so it is the total count.
        builder.Append(Name).Append("_bucket{le=\"+Inf\"} ").Append(count).Append('\n');
        builder.Append(Name).Append("_sum ").Append(MetricText.Format(sum)).Append('\n');
        builder.Append(Name).Append("_count ").Append(count).Append('\n');
    }
}

/// <summary>
/// The shared helpers of the exposition format: the label key and the number
/// formatting.
/// </summary>
internal static class MetricText
{
    /// <summary>
    /// The stable key of a label set. The labels are sorted by name, so the same
    /// set always produces the same key regardless of the order it was given in.
    /// </summary>
    internal static string LabelKey(params (string Key, string Value)[] labels)
    {
        if (labels.Length == 0)
        {
            return string.Empty;
        }

        var inner = string.Join(",", labels
            .OrderBy(label => label.Key, StringComparer.Ordinal)
            .Select(label => $"{label.Key}=\"{Escape(label.Value)}\""));

        return "{" + inner + "}";
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    /// <summary>
    /// Formats a number the way Prometheus expects it: the invariant culture, so
    /// a machine with a comma as the decimal separator does not write "1,5" into
    /// the exposition (which the parser would reject).
    /// </summary>
    internal static string Format(double value)
        => value.ToString("G17", CultureInfo.InvariantCulture);
}
