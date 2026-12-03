using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;

namespace UserManagement.Api.Controllers;

/// <summary>
/// The administrator view of the file storage (Phase 6).
///
/// <para>
/// The endpoints here answer the questions that an operator has when something went
/// wrong with the file storage:
/// </para>
/// <list type="bullet">
/// <item>"Are there images on the CDN that no record references any more?" - the
/// reconciliation report.</item>
/// <item>"How many deletions are still waiting for a retry?" - the queue counters.</item>
/// </list>
///
/// <para>
/// The report lists PUBLIC IDS and technical reasons. It never contains a name, a
/// document number, a date of birth or any other personal data - the assets are
/// identified by their public id alone.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/admin/file-storage")]
[Produces("application/json")]
[Authorize(Policy = AppPolicies.AdminOnly)]
public class FileStorageAdminController : AppControllerBase
{
    private readonly FileReconciliationService _reconciliation;
    private readonly IPendingFileDeletionRepository _pending;
    private readonly ICloudinaryStorage _cloudinary;

    public FileStorageAdminController(
        FileReconciliationService reconciliation,
        IPendingFileDeletionRepository pending,
        ICloudinaryStorage cloudinary)
    {
        _reconciliation = reconciliation;
        _pending = pending;
        _cloudinary = cloudinary;
    }

    /// <summary>
    /// Produces the reconciliation report: the assets that live on the CDN but are not
    /// referenced by any live record, plus the deletions that are still queued.
    /// </summary>
    [HttpGet("reconciliation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Reconciliation(CancellationToken cancellationToken)
    {
        var report = await _reconciliation.ReconcileAsync(cancellationToken: cancellationToken);

        return Ok(new
        {
            checkedAtUtc = report.CheckedAtUtc,
            referencedAssetCount = report.ReferencedCount,
            pendingDeletionCount = report.PendingDeletions,
            abandonedDeletionCount = report.AbandonedDeletions,
            orphanCount = report.Orphans.Count,
            orphans = report.Orphans.Select(o => new
            {
                publicId = o.PublicId,
                kind = o.Kind,
                bytes = o.Bytes,
                detail = o.Detail
            })
        });
    }

    /// <summary>
    /// The counters of the durable deletion queue, without the full report. It is the
    /// cheap endpoint a monitoring system can poll.
    /// </summary>
    [HttpGet("queue-status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> QueueStatus(CancellationToken cancellationToken)
    {
        var pendingCount = await _pending.CountPendingAsync(cancellationToken);
        var abandonedCount = await _pending.CountAbandonedAsync(cancellationToken);

        return Ok(new
        {
            configured = _cloudinary.IsConfigured,
            pendingDeletions = pendingCount,
            abandonedDeletions = abandonedCount
        });
    }
}
