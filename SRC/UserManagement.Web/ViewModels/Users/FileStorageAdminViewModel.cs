using UserManagement.Web.Services;

namespace UserManagement.Web.ViewModels.Users;

/// <summary>
/// The view model of the file-storage administration page (Phase 6).
///
/// <para>
/// The page shows the **reconciliation report**: the assets that live on the CDN but
/// are not referenced by any live record, plus the deletions that are still queued.
/// It is the operator's view of the orphaned PII copies - the ones that a failed
/// Cloudinary delete would leave behind.
/// </para>
///
/// <para>
/// The model carries public ids and technical reasons only. It never carries a name,
/// a document number or any other personal data.
/// </para>
/// </summary>
public class FileStorageAdminViewModel
{
    /// <summary>The reconciliation report, or <c>null</c> when it could not be loaded.</summary>
    public FileReconciliationDto? Report { get; set; }

    /// <summary>The counters of the durable deletion queue, or <c>null</c>.</summary>
    public FileStorageQueueStatusDto? QueueStatus { get; set; }

    /// <summary>Set when the report could not be loaded.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>True when the report was loaded and it lists nothing.</summary>
    public bool IsHealthy => Report is not null && Report.OrphanCount == 0;

    /// <summary>True when the report could not be loaded at all.</summary>
    public bool IsUnavailable => Report is null;

    /// <summary>
    /// A short, human-readable label for the kind of an orphan. The kinds come from
    /// the API and are technical, so they are translated here.
    /// </summary>
    public static string KindLabel(string kind) => kind switch
    {
        "Cdn" => "Trên CDN, không còn bản ghi tham chiếu",
        "PendingDeletion" => "Đang chờ xóa lại",
        "AbandonedDeletion" => "Đã bỏ cuộc — cần xóa thủ công",
        _ => kind
    };
}
