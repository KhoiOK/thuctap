using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UserManagement.Web.Services;
using UserManagement.Web.ViewModels.Users;

namespace UserManagement.Web.Controllers;

/// <summary>
/// The administrator view of the file storage (Phase 6).
///
/// <para>
/// The page answers the question an operator has when something went wrong with the
/// file storage: "are there images on the CDN that no record references any more?".
/// Without it an orphaned PII copy is invisible - the database does not point at it,
/// so nothing reports it.
/// </para>
///
/// <para>
/// The page is read-only on purpose. The reconciliation report NEVER deletes anything:
/// a report that deletes could remove an asset that a live record points at, and that
/// would be a data-loss bug. The actual removals are the business of the delete paths
/// and of the background retry job.
/// </para>
/// </summary>
[Route("Admin/FileStorage")]
[Authorize]
public class FileStorageAdminController : Controller
{
    private readonly IUsersApiClient _api;
    private readonly ILogger<FileStorageAdminController> _logger;

    public FileStorageAdminController(IUsersApiClient api, ILogger<FileStorageAdminController> logger)
    {
        _api = api;
        _logger = logger;
    }

    /// <summary>
    /// Renders the reconciliation report.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var model = new FileStorageAdminViewModel();

        try
        {
            // The two calls are independent: the counters are useful even when the
            // listing of the CDN fails, so a failure of one does not hide the other.
            model.QueueStatus = await _api.GetFileStorageQueueStatusAsync(cancellationToken);
            model.Report = await _api.GetReconciliationAsync(cancellationToken);

            if (model.Report is null)
            {
                model.ErrorMessage = "Không thể tải báo cáo đối soát file. Vui lòng thử lại sau.";
            }
        }
        catch (ApiTransportException ex)
        {
            _logger.LogWarning(ex, "The file-storage reconciliation report could not be loaded.");
            model.ErrorMessage = ex.Message;
        }

        return View(model);
    }
}
