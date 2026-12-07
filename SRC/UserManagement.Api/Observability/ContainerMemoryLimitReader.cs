using System.Diagnostics;
using System.Globalization;

namespace UserManagement.Api.Observability;

/// <summary>
/// Reads the memory limit of the container the process runs in.
///
/// <para>
/// <b>Why.</b> The alert on the memory pressure has to compare the resident memory
/// against the LIMIT of the container, not against an absolute number: the limit
/// is 512 MB in the compose file and something else in production, so an
/// absolute threshold would fire on one machine and on no other.
/// </para>
///
/// <para>
/// <b>The two cgroup layouts.</b> The layout of the cgroup changed in v2, and both
/// are still in the field:
/// </para>
/// <list type="bullet">
/// <item><b>v1</b> — <c>/sys/fs/cgroup/memory/memory.limit_in_bytes</c>.</item>
/// <item><b>v2</b> — <c>/sys/fs/cgroup/memory.max</c>, or the file of the cgroup
/// of the process when it is not the root one.</item>
/// </list>
///
/// <para>
/// A limit of <c>max</c> (v2) or of a huge number (v1) means "no limit", and is
/// reported as 0. The reader NEVER throws: a missing file, a permission error or
/// a garbage value means "no limit known", and a broken gauge must not break the
/// scrape.
/// </para>
/// </summary>
internal static class ContainerMemoryLimitReader
{
    /// <summary>
    /// The v1 limit that means "no limit". The kernel uses a huge number when the
    /// cgroup has no memory limit at all.
    /// </summary>
    private const long UnlimitedV1 = long.MaxValue / 4096;

    /// <summary>
    /// Reads the memory limit of the container, in bytes. 0 when it is unknown.
    /// </summary>
    public static double Read() => ReadLimitBytes();

    /// <summary>
    /// Reads the ratio between the resident memory and the limit of the container,
    /// between 0 and 1. 0 when the limit is unknown.
    /// </summary>
    public static double ReadRatio()
    {
        var limit = ReadLimitBytes();

        if (limit <= 0)
        {
            return 0d;
        }

        try
        {
            var used = Process.GetCurrentProcess().WorkingSet64;

            // The ratio is clamped: the working set can briefly exceed the limit
            // (the kernel counts the pages it cannot reclaim yet), and a ratio
            // above 1 would break the "0 to 1" contract of the metric.
            return Math.Clamp((double)used / limit, 0d, 1d);
        }
        catch (Exception)
        {
            return 0d;
        }
    }

    private static long ReadLimitBytes()
    {
        // v2 first: it is the layout of every current kernel.
        var v2 = ReadV2Limit();
        if (v2 > 0)
        {
            return v2;
        }

        return ReadV1Limit();
    }

    /// <summary>Reads the v2 limit: the "memory.max" file of the cgroup.</summary>
    private static long ReadV2Limit()
    {
        // The cgroup of the process is not always /sys/fs/cgroup itself - in a
        // Kubernetes pod it is a sub-directory. The path is read from the cgroup
        // file of the process.
        var limit = ReadFileValue("/sys/fs/cgroup/memory.max");

        if (limit is > 0 and < UnlimitedV1)
        {
            return limit.Value;
        }

        foreach (var relative in ReadProcessCgroupPath())
        {
            limit = ReadFileValue($"/sys/fs/cgroup/{relative}/memory.max");

            if (limit is > 0 and < UnlimitedV1)
            {
                return limit.Value;
            }
        }

        return 0;
    }

    /// <summary>Reads the v1 limit: the "memory.limit_in_bytes" file.</summary>
    private static long ReadV1Limit()
    {
        var limit = ReadFileValue("/sys/fs/cgroup/memory/memory.limit_in_bytes");

        if (limit is > 0 and < UnlimitedV1)
        {
            return limit.Value;
        }

        foreach (var relative in ReadProcessCgroupPath())
        {
            limit = ReadFileValue($"/sys/fs/cgroup/memory/{relative}/memory.limit_in_bytes");

            if (limit is > 0 and < UnlimitedV1)
            {
                return limit.Value;
            }
        }

        return 0;
    }

    /// <summary>
    /// Reads the cgroup path of the process from <c>/proc/self/cgroup</c>.
    /// </summary>
    /// <remarks>
    /// The file has one line per controller, in the form
    /// <c>0::/some/path</c>. The path of the first line that has one is
    /// returned - the layout of the other lines depends on the controller, and
    /// the memory one is the one that matters.
    /// </remarks>
    private static IEnumerable<string> ReadProcessCgroupPath()
    {
        var lines = ReadFileLines("/proc/self/cgroup");

        foreach (var line in lines)
        {
            // The format is "hierarchy-ID:controller-list:path".
            var lastColon = line.LastIndexOf(':');
            if (lastColon <= 0)
            {
                continue;
            }

            var path = line[(lastColon + 1)..].Trim();

            if (!string.IsNullOrEmpty(path) && path != "/")
            {
                yield return path.TrimStart('/');
            }
        }
    }

    /// <summary>
    /// Reads a file that holds a number. Returns null when the file does not
    /// exist, cannot be read, or does not hold a number.
    /// </summary>
    private static long? ReadFileValue(string path)
    {
        var text = ReadFileText(path);

        if (text is null)
        {
            return null;
        }

        // The v2 file holds the literal "max" when there is no limit.
        if (text.Trim().Equals("max", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return long.TryParse(
            text.Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var value)
                ? value
                : null;
    }

    private static string? ReadFileText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            // A missing file, a permission error or a race with the container
            // runtime: all of them mean "the limit is unknown", and none of them
            // may break the scrape.
            return null;
        }
    }

    private static string[] ReadFileLines(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }
}
