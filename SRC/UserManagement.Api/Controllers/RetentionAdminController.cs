using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Retention;

namespace UserManagement.Api.Controllers;

/// <summary>
/// The administrator view of the retention policy (F-07).
///
/// <para>
/// The retention policy is a legal obligation, and a legal obligation needs an
/// operator who can see what it does and what it has done. This controller gives
/// that operator exactly two things:
/// </para>
/// <list type="bullet">
/// <item>the <b>preview</b> - what the purge WOULD delete right now, without
/// deleting anything;</item>
/// <item>the <b>run</b> - the purge itself, on demand.</item>
/// </list>
///
/// <para>
/// The background job runs the same purge on a schedule; this controller is the
/// manual lever, for the moment an administrator needs to act before the next
/// scheduled run.
/// </para>
///
/// <para>
/// Like the file-storage report, the answers contain no personal data: only
/// counts, instants and the technical public ids of the assets whose deletion
/// failed.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/admin/retention")]
[Produces("application/json")]
[Authorize(Policy = AppPolicies.AdminOnly)]
public class RetentionAdminController : AppControllerBase
{
    private readonly RetentionService _retention;
    private readonly DataRetentionOptions _options;

    public RetentionAdminController(
        RetentionService retention,
        IOptions<DataRetentionOptions> options)
    {
        _retention = retention;
        _options = options.Value;
    }

    /// <summary>
    /// The configuration of the policy and the current backlog - the answer to
    /// "what would the purge delete right now?".
    ///
    /// <para>
    /// It never deletes anything. This is the endpoint an administrator calls
    /// before enabling the purge.
    /// </para>
    /// </summary>
    [HttpGet("preview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Preview(CancellationToken cancellationToken)
    {
        var result = await _retention.PurgeAsync(dryRun: true, cancellationToken);

        return Ok(new
        {
            policy = new
            {
                identityDocumentImageDays = _options.IdentityDocumentImageDays,
                auditLogDays = _options.AuditLogDays,
                purgeIntervalHours = _options.PurgeIntervalHours,
                purgeEnabled = _options.PurgeEnabled,
                batchSize = _options.BatchSize
            },
            preview = new
            {
                ranAtUtc = result.RanAtUtc,
                cutOffUtc = result.CutOffUtc,
                candidateCount = result.Examined,
                auditEntriesPendingPurge = result.AuditEntriesPendingPurge
            }
        });
    }

    /// <summary>
    /// Runs the purge now.
    ///
    /// <para>
    /// The delete is durable: an asset whose deletion fails is queued and retried,
    /// and it is NOT counted as purged - because the image is still on the CDN.
    /// </para>
    /// </summary>
    /// <param name="dryRun">
    /// When <c>true</c>, the purge only reports what it would do. The default is
    /// <c>false</c>: an explicit call to this endpoint is an explicit request to
    /// purge.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("purge")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Purge(
        [FromQuery] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        var result = await _retention.PurgeAsync(dryRun, cancellationToken);

        return Ok(new
        {
            ranAtUtc = result.RanAtUtc,
            dryRun = result.DryRun,
            cutOffUtc = result.CutOffUtc,
            examined = result.Examined,
            imagesDeleted = result.ImagesDeleted,
            failed = result.Failed,
            auditEntriesWritten = result.AuditEntriesWritten,
            auditEntriesPurged = result.AuditEntriesPurged,
            failedPublicIds = result.FailedPublicIds
        });
    }
}
