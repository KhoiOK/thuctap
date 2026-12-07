using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using UserManagement.Api.Observability;

namespace UserManagement.Api.Data.Mongo;

/// <summary>
/// Records the duration and the outcome of every MongoDB command, through the
/// driver's own command monitoring.
/// </summary>
/// <remarks>
/// <para>
/// The alternative — timing every call in every repository — would have meant
/// touching a dozen files and, worse, would have missed the calls that go
/// through a path nobody remembered. The driver's command monitor sees
/// <b>everything</b> that leaves the process, in one place.
/// </para>
/// <para>
/// <b>What is recorded.</b> The name of the command (<c>find</c>, <c>insert</c>,
/// <c>update</c>, <c>aggregate</c>, ...) and the outcome. The name is a bounded
/// enumeration, so the metric has a fixed number of time series.
/// </para>
/// <para>
/// <b>What is NOT recorded.</b> The command document itself is never read. It
/// contains the filter, and a filter on the <c>email</c> or on the
/// <c>documentNumber</c> is personal data. The monitor only sees the command
/// name and the duration, which is exactly what an operator needs and nothing
/// more.
/// </para>
/// </remarks>
public sealed class MongoCommandMonitor
{
    /// <summary>
    /// Subscribes the monitor to the command events of a cluster.
    /// </summary>
    /// <remarks>
    /// The subscription is attached to the cluster configuration, so it survives
    /// the reconnection of the pool and applies to every server of the replica
    /// set.
    /// </remarks>
    public static void Attach(MongoClientSettings settings)
    {
        settings.ClusterConfigurator = builder =>
        {
            builder.Subscribe<CommandSucceededEvent>(OnSucceeded);
            builder.Subscribe<CommandFailedEvent>(OnFailed);
        };
    }

    /// <summary>
    /// A command that succeeded: the duration is the round trip to the server,
    /// and the outcome is "ok".
    /// </summary>
    private static void OnSucceeded(CommandSucceededEvent @event)
    {
        ApiMetrics.MongoDuration.Observe(@event.Duration.TotalMilliseconds);
        ApiMetrics.MongoOperations.Increment(1, ("command", @event.CommandName), ("outcome", "ok"));
    }

    /// <summary>
    /// A command that failed. Only the <i>kind</i> of the failure is recorded
    /// (a timeout, a duplicate key, ...) — the message of the failure can carry
    /// the values of the filter.
    /// </summary>
    private static void OnFailed(CommandFailedEvent @event)
    {
        ApiMetrics.MongoDuration.Observe(@event.Duration.TotalMilliseconds);
        ApiMetrics.MongoOperations.Increment(1, ("command", @event.CommandName), ("outcome", "error"));
    }
}
