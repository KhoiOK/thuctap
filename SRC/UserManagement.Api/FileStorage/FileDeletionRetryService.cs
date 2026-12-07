using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Observability;

namespace UserManagement.Api.FileStorage;

/// <summary>
/// Configuration of the background job that drains the pending-deletion queue
/// (Phase 6).
/// </summary>
public class FileStorageMaintenanceOptions
{
    public const string SectionName = "FileStorageMaintenance";

    /// <summary>
    /// How often the queue is drained. The default is 5 minutes: fast enough that a
    /// Cloudinary outage is recovered from quickly, slow enough that the job does not
    /// hammer the API.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How many records are processed in one run.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How many failed attempts a record gets before it is abandoned. An abandoned
    /// record is not retried any more - it is reported as a permanent orphan, because
    /// a deletion that keeps failing for days is a configuration problem, not a
    /// transient outage.
    /// </summary>
    public int MaxAttempts { get; set; } = 12;

    /// <summary>
    /// How long the job waits before its first run after the application started. The
    /// delay gives the application the time to finish starting up.
    /// </summary>
    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Whether the reconciliation report (the list of the assets that are on the CDN
    /// but not referenced by any record) is produced. The report itself is written by
    /// <see cref="FileReconciliationService"/>; this flag only controls whether the
    /// job calls it.
    /// </summary>
    public bool RunReconciliation { get; set; } = true;
}

/// <summary>
/// Background job that drains the durable queue of the pending asset deletions
/// (Phase 6).
///
/// <para>
/// It closes audit finding <b>P1-08</b>: "Cloudinary deletion failures are logged but
/// never retried". Every delete that could not be completed leaves a record in the
/// <c>pendingFileDeletions</c> collection, and this job retries them until they
/// succeed.
/// </para>
///
/// <para>
/// The job is deliberately conservative: it processes a bounded batch, it never
/// deletes an asset that a live record points at (the queue only holds assets whose
/// record is already gone), and it gives up after a configurable number of attempts
/// instead of retrying forever.
/// </para>
/// </summary>
public class FileDeletionRetryService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly FileStorageMaintenanceOptions _options;
    private readonly ILogger<FileDeletionRetryService> _logger;

    public FileDeletionRetryService(
        IServiceScopeFactory scopeFactory,
        IOptions<FileStorageMaintenanceOptions> options,
        ILogger<FileDeletionRetryService> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the application time to finish starting up.
        try
        {
            await Task.Delay(_options.StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainQueueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The pending file deletion job failed.");
            }

            try
            {
                await Task.Delay(_options.RetryInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Processes one batch of the queue. Returns the number of assets that were
    /// deleted during the run.
    /// </summary>
    /// <remarks>
    /// The method is <c>internal</c> so the tests can drive it directly instead of
    /// waiting for the timer.
    /// </remarks>
    internal async Task<int> DrainQueueAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var pending = scope.ServiceProvider.GetRequiredService<IPendingFileDeletionRepository>();
        var cloudinary = scope.ServiceProvider.GetRequiredService<ICloudinaryStorage>();
        var time = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        var records = await pending.ListPendingAsync(_options.BatchSize, cancellationToken);

        // The depth of the queue is published on every run, so that the alerting
        // can see whether the pipeline is draining (F-05).
        await PublishQueueDepthAsync(pending, cancellationToken);

        if (records.Count == 0)
        {
            return 0;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var deleted = 0;

        foreach (var record in records)
        {
            if (record.AbandonedAt is not null)
            {
                continue;
            }

            try
            {
                var failed = await cloudinary.DeleteAsync(new[] { record.PublicId }, cancellationToken);

                if (failed.Count == 0)
                {
                    // The asset is gone - the obligation is discharged.
                    await pending.CompleteAsync(record.Id, cancellationToken);
                    deleted++;
                    _logger.LogInformation(
                        "The orphaned Cloudinary asset {PublicId} was deleted by the retry job.",
                        record.PublicId);
                    continue;
                }

                await HandleFailureAsync(pending, record, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex,
                    "The orphaned Cloudinary asset {PublicId} could not be deleted by the retry job.",
                    record.PublicId);

                await HandleFailureAsync(pending, record, now, cancellationToken);
            }
        }

        if (deleted > 0)
        {
            _logger.LogInformation("The retry job deleted {Count} orphaned asset(s).", deleted);
        }

        return deleted;
    }

    /// <summary>
    /// Publishes the depth of the queue as metrics.
    /// </summary>
    /// <remarks>
    /// The alert on the stalled pipeline reads them: a queue that is not shrinking
    /// while there is work to do means the retry job is stuck. The publication
    /// never throws - a counter that cannot be read must not stop the job.
    /// </remarks>
    private async Task PublishQueueDepthAsync(
        IPendingFileDeletionRepository pending,
        CancellationToken cancellationToken)
    {
        try
        {
            ApiMetrics.PendingFileDeletions.Set(await pending.CountPendingAsync(cancellationToken));
            ApiMetrics.AbandonedFileDeletions.Set(await pending.CountAbandonedAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The depth of the pending deletion queue could not be published.");
        }
    }

    /// <summary>
    /// Records a failed attempt and abandons the record when it has exhausted its
    /// attempts.
    /// </summary>
    private async Task HandleFailureAsync(
        IPendingFileDeletionRepository pending,
        Data.Mongo.Documents.PendingFileDeletionDocument record,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var attempts = record.AttemptCount + 1;

        if (attempts >= _options.MaxAttempts)
        {
            await pending.AbandonAsync(record.Id, now, cancellationToken);
            _logger.LogError(
                "The Cloudinary asset {PublicId} was abandoned after {Attempts} failed attempts. " +
                "It is still on the CDN and must be removed by hand.",
                record.PublicId, attempts);
            return;
        }

        await pending.RecordFailureAsync(
            record.Id,
            $"Cloudinary delete failed after {attempts} attempt(s).",
            now,
            cancellationToken);
    }
}
