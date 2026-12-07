using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Retention;

namespace UserManagement.Api.Data.Retention;

/// <summary>
/// The background job that enforces the retention policy (F-07).
///
/// <para>
/// It runs on a fixed interval - every 24 hours by default - and hands the work to
/// <see cref="RetentionService"/>. The job itself is deliberately thin: it owns the
/// schedule and the error handling, and nothing else, so that the retention logic
/// can be tested without a background loop.
/// </para>
///
/// <para>
/// The job honours the <see cref="DataRetentionOptions.PurgeEnabled"/> switch. When
/// the switch is off, the job still runs, but it only REPORTS what it would delete -
/// so an operator can watch the backlog shrink towards the right size before
/// letting it act.
/// </para>
/// </summary>
public class RetentionPurgeService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DataRetentionOptions _options;
    private readonly ILogger<RetentionPurgeService> _logger;

    public RetentionPurgeService(
        IServiceScopeFactory scopeFactory,
        IOptions<DataRetentionOptions> options,
        ILogger<RetentionPurgeService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>How often the job runs.</summary>
    private TimeSpan Interval => _options.PurgeInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the application time to finish starting up.
        await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PurgeOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A failure of the purge must never kill the host: the application
                // still serves traffic, and the next run retries.
                _logger.LogError(ex, "The retention purge job failed.");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs one purge pass. Internal so that the tests can drive it directly,
    /// without waiting for the background loop.
    /// </summary>
    internal async Task<RetentionPurgeResult> PurgeOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<RetentionService>();

        // When the purge is switched off, the pass runs in the dry-run mode: it
        // reports what it would do and deletes nothing.
        var dryRun = !_options.PurgeEnabled;

        if (dryRun)
        {
            _logger.LogInformation(
                "The automatic retention purge is disabled (DataRetention:PurgeEnabled=false); running in dry-run mode.");
        }

        return await retention.PurgeAsync(dryRun, cancellationToken);
    }
}
