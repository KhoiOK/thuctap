using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UserManagement.Web.Services;
using UserManagement.Web.ViewModels.Users;

namespace UserManagement.Web.Controllers;

/// <summary>
/// UI-Spec §2: top-level controller for user-facing screens. Base route /Users.
/// All data access goes through <see cref="IUsersApiClient"/>.
///
/// <para>
/// <b>Authorization (Phase 1).</b> The whole controller requires a signed-in
/// operator; the login page lives in the <see cref="AccountController"/>.
/// </para>
/// </summary>
[Route("Users")]
[Authorize]
public class UsersController : Controller
{
    private readonly IUsersApiClient _api;
    private readonly ILogger<UsersController> _logger;

    private static readonly string[] AllowedSortBy = { "fullName", "email", "createdAt" };
    private static readonly string[] AllowedSortOrder = { "asc", "desc" };

    public UsersController(IUsersApiClient api, ILogger<UsersController> logger)
    {
        _api = api;
        _logger = logger;
    }

    // =================== SCR-01: List ===================

    [HttpGet("")]
    public async Task<IActionResult> Index(
        [FromQuery] string? keyword,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string sortBy = "createdAt",
        [FromQuery] string sortOrder = "desc",
        CancellationToken cancellationToken = default)
    {
        // Clamp inputs to known allowed values so the API doesn't 400.
        page = page < 1 ? 1 : page;
        pageSize = pageSize switch
        {
            <= 0 => 10,
            > 100 => 100,
            _ => pageSize
        };
        if (!AllowedSortBy.Contains(sortBy, StringComparer.OrdinalIgnoreCase)) sortBy = "createdAt";
        if (!AllowedSortOrder.Contains(sortOrder, StringComparer.OrdinalIgnoreCase)) sortOrder = "desc";

        var vm = new UserListViewModel
        {
            Keyword = keyword,
            Page = page,
            PageSize = pageSize,
            SortBy = sortBy,
            SortOrder = sortOrder
        };

        try
        {
            var result = await _api.ListAsync(keyword, page, pageSize, sortBy, sortOrder, cancellationToken);
            if (result.IsSuccess)
            {
                vm.Result = result.Value;
            }
            else
            {
                vm.ErrorMessage = result.GetDisplayMessage();
            }
        }
        catch (ApiTransportException ex)
        {
            vm.ErrorMessage = ex.Message;
        }
        return View(vm);
    }

    // =================== SCR-01b: Live search ===================
    //
    // The JSON twin of the list page. It backs the live search of the list: the
    // browser asks for it as the user types, and the response replaces the rows
    // of the table without a full page reload.
    //
    // It is deliberately a separate endpoint instead of a query parameter of
    // `Index`: the HTML page is heavy (the layout, the sidebar, the scripts) and
    // re-rendering it on every keystroke would waste the bandwidth and the
    // main-thread time of the browser for a list of a few rows.
    //
    // The `keyword` is validated here, not only in the API: the endpoint is
    // public to the signed-in operator, and a 101-character keyword is a
    // mistake, not a query.
    [HttpGet("Search")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Search(
        [FromQuery] string? keyword,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string sortBy = "createdAt",
        [FromQuery] string sortOrder = "desc",
        CancellationToken cancellationToken = default)
    {
        page = page < 1 ? 1 : page;
        pageSize = pageSize switch
        {
            <= 0 => 10,
            > 100 => 100,
            _ => pageSize
        };
        if (!AllowedSortBy.Contains(sortBy, StringComparer.OrdinalIgnoreCase)) sortBy = "createdAt";
        if (!AllowedSortOrder.Contains(sortOrder, StringComparer.OrdinalIgnoreCase)) sortOrder = "desc";

        var trimmed = (keyword ?? string.Empty).Trim();
        if (trimmed.Length > 100)
        {
            trimmed = trimmed[..100];
        }

        try
        {
            var result = await _api.ListAsync(
                string.IsNullOrWhiteSpace(trimmed) ? null : trimmed,
                page,
                pageSize,
                sortBy,
                sortOrder,
                cancellationToken);

            if (result.IsSuccess && result.Value is { } pageResult)
            {
                return Json(new
                {
                    ok = true,
                    totalItems = pageResult.TotalItems,
                    totalPages = pageResult.TotalPages,
                    page = pageResult.Page,
                    pageSize = pageResult.PageSize,
                    items = pageResult.Items
                });
            }

            // The error is reported in the SAME shape as the success, so the
            // browser has exactly one code path to render.
            return Json(new
            {
                ok = false,
                message = result.GetDisplayMessage(),
                totalItems = 0,
                totalPages = 0,
                page = page,
                pageSize = pageSize,
                items = Array.Empty<object>()
            });
        }
        catch (ApiTransportException ex)
        {
            return Json(new
            {
                ok = false,
                message = ex.Message,
                totalItems = 0,
                totalPages = 0,
                page = page,
                pageSize = pageSize,
                items = Array.Empty<object>()
            });
        }
    }

    // =================== SCR-01c: Duplicate check ===================
    //
    // The create form asks the server whether an e-mail (or a phone number)
    // is already taken, so the operator learns about a duplicate BEFORE the
    // form is submitted - instead of after a failed round trip.
    //
    // This is a pre-check, not a guarantee: the database keeps the unique
    // index, and the API answers 409 when two operators race each other.
    // The check only makes the common case obvious.
    [HttpGet("CheckDuplicate")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> CheckDuplicate(
        [FromQuery] string? email,
        [FromQuery] string? phoneNumber,
        [FromQuery] Guid? excludeId,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();
        var trimmedPhone = (phoneNumber ?? string.Empty).Trim();

        if (trimmedEmail.Length == 0 && trimmedPhone.Length == 0)
        {
            return Json(new { ok = true, duplicate = false, field = (string?)null, message = (string?)null });
        }

        // The search is done on the field that was filled in. The e-mail is
        // the stronger signal, so it wins when both are present.
        var keyword = trimmedEmail.Length > 0 ? trimmedEmail : trimmedPhone;
        var field = trimmedEmail.Length > 0 ? "email" : "phoneNumber";

        try
        {
            var result = await _api.ListAsync(keyword, 1, 50, "createdAt", "desc", cancellationToken);
            if (!result.IsSuccess || result.Value is not { } page)
            {
                // The check is a convenience: when the server cannot answer, the
                // form must still work. So the answer is "no duplicate".
                return Json(new { ok = true, duplicate = false, field = (string?)null, message = (string?)null });
            }

            foreach (var item in page.Items)
            {
                // The record that is being edited does not conflict with itself.
                if (excludeId is { } excluded && item.Id == excluded)
                {
                    continue;
                }

                var isDuplicate = field == "email"
                    ? string.Equals(item.Email, trimmedEmail, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(item.PhoneNumber, trimmedPhone, StringComparison.Ordinal);

                if (!isDuplicate)
                {
                    continue;
                }

                var message = field == "email"
                    ? $"Email \"{trimmedEmail}\" đã được dùng bởi người dùng \"{item.FullName}\"."
                    : $"Số điện thoại \"{trimmedPhone}\" đã được dùng bởi người dùng \"{item.FullName}\".";

                return Json(new { ok = true, duplicate = true, field, message });
            }

            return Json(new { ok = true, duplicate = false, field = (string?)null, message = (string?)null });
        }
        catch (ApiTransportException)
        {
            // The check is a convenience: when the server cannot answer, the
            // form must still work. So the answer is "no duplicate".
            return Json(new { ok = true, duplicate = false, field = (string?)null, message = (string?)null });
        }
    }

    // =================== SCR-02: Details ===================

    [HttpGet("Details/{id:guid}")]
    public async Task<IActionResult> Details(Guid id, [FromQuery] string? returnUrl, CancellationToken cancellationToken = default)
    {
        var vm = new UserDetailViewModel
        {
            ReturnUrl = SanitizeReturnUrl(returnUrl)
        };
        try
        {
            var result = await _api.GetByIdAsync(id, cancellationToken);
            if (result.IsSuccess)
            {
                vm.User = result.Value;
            }
            else if (result.StatusCode == 404)
            {
                TempData["Error"] = "Người dùng không tồn tại hoặc đã bị xóa.";
                return RedirectToAction(nameof(Index));
            }
            else
            {
                vm.ErrorMessage = result.GetDisplayMessage();
            }
        }
        catch (ApiTransportException ex)
        {
            vm.ErrorMessage = ex.Message;
        }

        // The OCR processing history (Phase 9, F-03). It is a convenience, not a
        // precondition: when it cannot be loaded, the page still shows the
        // documents. The failure is only logged - a broken history must never
        // hide the profile of the user.
        try
        {
            var history = await _api.GetOcrHistoryAsync(id, 20, cancellationToken);
            if (history.IsSuccess && history.Value is not null)
            {
                vm.OcrHistory = new OcrHistoryViewModel { Items = history.Value };
            }
            else if (history.StatusCode != 404)
            {
                _logger.LogWarning("Could not load the OCR history of user {UserId}: {Message}", id, history.GetDisplayMessage());
            }
        }
        catch (ApiTransportException ex)
        {
            _logger.LogWarning(ex, "Transport error while loading the OCR history of user {UserId}.", id);
        }

        return View(vm);
    }

    // =================== SCR-03: Create ===================

    [HttpGet("Create")]
    public IActionResult Create([FromQuery] string? returnUrl)
    {
        var vm = new UserFormViewModel
        {
            ReturnUrl = SanitizeReturnUrl(returnUrl)
        };
        return View(vm);
    }
    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(UserFormViewModel vm, CancellationToken cancellationToken = default)
    {
        vm.ReturnUrl = SanitizeReturnUrl(vm.ReturnUrl);

        // Trim user input before sending (UI-Spec §5.3).
        vm.FullName = vm.FullName?.Trim() ?? string.Empty;
        vm.Email = vm.Email?.Trim() ?? string.Empty;
        vm.PhoneNumber = vm.PhoneNumber?.Trim() ?? string.Empty;
        vm.Address = vm.Address?.Trim();

        if (!ModelState.IsValid) return View(vm);

        var request = new UserUpsertRequest(
            FullName: vm.FullName,
            Email: vm.Email,
            PhoneNumber: vm.PhoneNumber,
            DateOfBirth: vm.DateOfBirth,
            Gender: string.IsNullOrEmpty(vm.Gender) ? null : vm.Gender,
            Address: vm.Address);

        try
        {
            var result = await _api.CreateAsync(request, cancellationToken);
            if (result.IsSuccess && result.Value is not null)
            {
                TempData["Toast"] = $"Đã thêm người dùng {result.Value.FullName}.";
                return RedirectToAction(nameof(Details), new { id = result.Value.Id, returnUrl = vm.ReturnUrl });
            }
            MapProblemToModelState(result, vm);
        }
        catch (ApiTransportException ex)
        {
            vm.GeneralError = ex.Message;
        }
        return View(vm);
    }

    // =================== SCR-03b: Quick Create ===================

    /// <summary>
    /// Renders the "Thêm User nhanh" page. The form can either be filled manually or
    /// pre-filled by an OCR preview of the CCCD images (API-12b).
    /// </summary>
    [HttpGet("QuickCreate")]
    public IActionResult QuickCreate([FromQuery] string? returnUrl)
    {
        var vm = new QuickCreateUserViewModel
        {
            ReturnUrl = SanitizeReturnUrl(returnUrl)
        };
        return View(vm);
    }

    /// <summary>
    /// Runs the OCR preview (API-12b) and returns the extracted fields as JSON so the
    /// form can pre-fill itself. The preview is user-independent: it neither creates a
    /// user nor persists a scan, so a failure never blocks the manual flow.
    /// </summary>
    [HttpPost("QuickCreate/OcrPreview")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(25_000_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 25_000_000)]
    public async Task<IActionResult> QuickCreateOcrPreview(
        [FromForm] string documentType,
        [FromForm] IFormFile? frontImage,
        [FromForm] IFormFile? backImage,
        CancellationToken cancellationToken = default)
    {
        try
        {
            OcrQualityDto? quality = null;

            var result = await _api.PreviewOcrAsync(documentType, frontImage, backImage, quality, cancellationToken);
            if (result is null)
            {
                // The quality of the photo (Phase 9, F-02) travels with the
                // failure: an unreadable photo is exactly the case where the
                // user needs to know WHY ("the photo is blurry"), not only that
                // the scan failed.
                return StatusCode(StatusCodes.Status400BadRequest, new
                {
                    ok = false,
                    message = "Không đọc được thông tin giấy tờ. Bạn vẫn có thể nhập thủ công.",
                    quality
                });
            }

            return Json(new { ok = true, data = result });
        }
        catch (ApiTransportException ex)
        {
            _logger.LogWarning(ex, "Transport error during the OCR preview.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false,
                message = "Dịch vụ quét tự động đang không khả dụng. Bạn có thể nhập thông tin thủ công."
            });
        }
    }

    /// <summary>
    /// Creates the user from the quick-create form and - when the OCR branch was used -
    /// the identity document in a second step.
    ///
    /// The user is created FIRST because the identity document is always owned by an
    /// existing user (the API enforces the foreign key). If the document step fails the
    /// user is kept: the page shows "User đã được tạo; giấy tờ chưa được lưu" and offers
    /// to continue with the document only, so the user is never created twice
    /// (business rule 7).
    /// </summary>
    [HttpPost("QuickCreate")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuickCreate(QuickCreateUserViewModel vm, CancellationToken cancellationToken = default)
    {
        vm.ReturnUrl = SanitizeReturnUrl(vm.ReturnUrl);
        vm.Mode = vm.IsOcrMode ? QuickCreateUserViewModel.ModeOcr : QuickCreateUserViewModel.ModeManual;

        vm.FullName = vm.FullName?.Trim() ?? string.Empty;
        vm.Email = vm.Email?.Trim() ?? string.Empty;
        vm.PhoneNumber = vm.PhoneNumber?.Trim() ?? string.Empty;
        vm.Address = vm.Address?.Trim();
        vm.DocumentNumber = vm.DocumentNumber?.Trim();

        // The identity-document rules must NOT block the user creation. The document is
        // a separate step that runs AFTER the user exists (business rule 7): a bad
        // document number must not prevent the user from being created. So the document
        // errors are collected separately and re-applied to the document step only.
        var documentErrors = vm.ValidateDocument();

        if (!ModelState.IsValid)
        {
            return View(vm);
        }

        var request = new UserUpsertRequest(
            FullName: vm.FullName,
            Email: vm.Email,
            PhoneNumber: vm.PhoneNumber,
            DateOfBirth: vm.DateOfBirth,
            Gender: string.IsNullOrEmpty(vm.Gender) ? null : vm.Gender,
            Address: vm.Address);

        try
        {
            var result = await _api.CreateAsync(request, cancellationToken);
            if (!result.IsSuccess || result.Value is null)
            {
                MapProblemToModelState(result, vm);
                return View(vm);
            }

            var created = result.Value;

            // ---------- Step 2: the identity document (OCR branch only) ----------
            if (vm.CreateDocument)
            {
                // The client-side document errors are only a pre-check: the API is the
                // authority. They are reported on the document step, never on the user.
                if (documentErrors.Count > 0)
                {
                    return RedirectToDocumentForm(
                        created.Id,
                        vm,
                        documentErrors.ToDictionary(kv => kv.Key, kv => kv.Value),
                        invalid: true);
                }

                var documentResult = await _api.CreateDocumentAsync(
                    created.Id,
                    vm.DocumentType,
                    vm.DocumentNumber ?? string.Empty,
                    vm.IssuedDate,
                    vm.ExpiryDate,
                    vm.FrontImage,
                    vm.BackImage,
                    cancellationToken);

                if (!documentResult.IsSuccess)
                {
                    // The user exists - do NOT create it again. Send the user straight to
                    // the document form (pre-filled with what they already entered) so
                    // they can retry without walking through the details page first.
                    return RedirectToDocumentForm(
                        created.Id,
                        vm,
                        documentResult.FieldErrors,
                        invalid: false,
                        failureMessage: documentResult.GetDisplayMessage());
                }
            }

            TempData["Toast"] = vm.CreateDocument
                ? $"Đã thêm người dùng {created.FullName} kèm giấy tờ."
                : $"Đã thêm người dùng {created.FullName}.";
            return RedirectToAction(nameof(Details), new { id = created.Id, returnUrl = vm.ReturnUrl });
        }
        catch (ApiTransportException ex)
        {
            vm.GeneralError = ex.Message;
        }
        return View(vm);
    }

    /// <summary>
    /// Redirects to the identity-document form after the user was created but the
    /// document step failed (business rule 7).
    ///
    /// The user must not be created again, so the flow continues on the document
    /// form. The values the user already typed are carried over as query parameters
    /// so nothing has to be re-entered, and the API error is shown on the form.
    /// </summary>
    private IActionResult RedirectToDocumentForm(
        Guid userId,
        QuickCreateUserViewModel vm,
        IReadOnlyDictionary<string, string[]>? fieldErrors,
        bool invalid,
        string? failureMessage = null)
    {
        var message = invalid
            ? "Người dùng đã được tạo nhưng thông tin giấy tờ chưa hợp lệ. Vui lòng kiểm tra lại bên dưới."
            : $"Người dùng đã được tạo nhưng giấy tờ chưa được lưu. Vui lòng thử lại bên dưới"
                + (string.IsNullOrWhiteSpace(failureMessage) ? "." : $": {failureMessage}")
                + " Thông tin giấy tờ đã được điền sẵn; ảnh scan cần chọn lại.";

        TempData["Error"] = message;

        return RedirectToAction(
            "Create",
            "Documents",
            new
            {
                userId,
                returnUrl = vm.ReturnUrl,
                documentType = vm.DocumentType,
                documentNumber = vm.DocumentNumber,
                issuedDate = vm.IssuedDate,
                expiryDate = vm.ExpiryDate
            });
    }

    // =================== SCR-04: Edit ===================

    [HttpGet("Edit/{id:guid}")]
    public async Task<IActionResult> Edit(Guid id, [FromQuery] string? returnUrl, CancellationToken cancellationToken = default)
    {
        var vm = new UserFormViewModel
        {
            Id = id,
            ReturnUrl = SanitizeReturnUrl(returnUrl)
        };
        try
        {
            var result = await _api.GetByIdAsync(id, cancellationToken);
            if (result.IsSuccess && result.Value is not null)
            {
                vm.FullName = result.Value.FullName;
                vm.Email = result.Value.Email;
                vm.PhoneNumber = result.Value.PhoneNumber;
                vm.DateOfBirth = result.Value.DateOfBirth;
                vm.Gender = result.Value.Gender;
                vm.Address = result.Value.Address;
            }
            else if (result.StatusCode == 404)
            {
                TempData["Error"] = "Người dùng không tồn tại hoặc đã bị xóa.";
                return RedirectToAction(nameof(Index));
            }
            else
            {
                vm.GeneralError = result.GetDisplayMessage();
            }
        }
        catch (ApiTransportException ex)
        {
            vm.GeneralError = ex.Message;
        }
        return View(vm);
    }

    [HttpPost("Edit/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(Guid id, UserFormViewModel vm, CancellationToken cancellationToken = default)
    {
        vm.Id = id;
        vm.ReturnUrl = SanitizeReturnUrl(vm.ReturnUrl);

        vm.FullName = vm.FullName?.Trim() ?? string.Empty;
        vm.Email = vm.Email?.Trim() ?? string.Empty;
        vm.PhoneNumber = vm.PhoneNumber?.Trim() ?? string.Empty;
        vm.Address = vm.Address?.Trim();

        if (!ModelState.IsValid) return View(vm);

        var request = new UserUpsertRequest(
            FullName: vm.FullName,
            Email: vm.Email,
            PhoneNumber: vm.PhoneNumber,
            DateOfBirth: vm.DateOfBirth,
            Gender: string.IsNullOrEmpty(vm.Gender) ? null : vm.Gender,
            Address: vm.Address);

        try
        {
            var result = await _api.UpdateAsync(id, request, cancellationToken);
            if (result.IsSuccess)
            {
                TempData["Toast"] = "Đã lưu thay đổi.";
                return RedirectToAction(nameof(Details), new { id, returnUrl = vm.ReturnUrl });
            }
            MapProblemToModelState(result, vm);
        }
        catch (ApiTransportException ex)
        {
            vm.GeneralError = ex.Message;
        }
        return View(vm);
    }

    // =================== SCR-05: Delete ===================

    [HttpPost("Delete/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, [FromForm] string? returnUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _api.DeleteAsync(id, cancellationToken);
            if (result.IsSuccess)
            {
                TempData["Toast"] = "Đã xóa người dùng.";
                var safe = SanitizeReturnUrl(returnUrl);
                if (!string.IsNullOrEmpty(safe)) return Redirect(safe);
                return RedirectToAction(nameof(Index));
            }
            TempData["Error"] = result.GetDisplayMessage();
        }
        catch (ApiTransportException ex)
        {
            TempData["Error"] = ex.Message;
        }
        var safe2 = SanitizeReturnUrl(returnUrl);
        if (!string.IsNullOrEmpty(safe2)) return Redirect(safe2);
        return RedirectToAction(nameof(Index));
    }

    // =================== SCR-05b: the deleted users (restore) ===================

    /// <summary>
    /// Lists the soft-deleted users so that they can be restored.
    /// </summary>
    /// <remarks>
    /// The soft-delete is reversible (Phase 2), but a reversible action that nobody
    /// can reach is not really reversible. This page is the way back.
    /// </remarks>
    [HttpGet("Deleted")]
    public async Task<IActionResult> Deleted(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var model = new DeletedUserListViewModel { Page = page, PageSize = pageSize };

        try
        {
            var result = await _api.ListDeletedAsync(page, pageSize, cancellationToken);
            if (result.IsSuccess)
            {
                model.Result = result.Value;
            }
            else
            {
                model.ErrorMessage = result.GetDisplayMessage();
            }
        }
        catch (ApiTransportException ex)
        {
            _logger.LogWarning(ex, "The deleted-user listing could not be loaded.");
            model.ErrorMessage = ex.Message;
        }

        return View(model);
    }

    // =================== SCR-05c: Restore ===================
    /// <summary>
    /// Undoes a soft-delete. The API quarantines the identity documents of a
    /// deleted person instead of destroying them, so the restore brings them back
    /// too.
    /// </summary>
    [HttpPost("Restore/{id:guid}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(Guid id, [FromForm] string? returnUrl, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _api.RestoreAsync(id, cancellationToken);
            if (result.IsSuccess)
            {
                TempData["Toast"] = "Đã khôi phục người dùng.";
                var safe = SanitizeReturnUrl(returnUrl);
                if (!string.IsNullOrEmpty(safe)) return Redirect(safe);
                return RedirectToAction(nameof(Index));
            }
            TempData["Error"] = result.GetDisplayMessage();
        }
        catch (ApiTransportException ex)
        {
            TempData["Error"] = ex.Message;
        }
        var safe2 = SanitizeReturnUrl(returnUrl);
        if (!string.IsNullOrEmpty(safe2)) return Redirect(safe2);
        return RedirectToAction(nameof(Index));
    }

    // =================== helpers ===================

    /// <summary>
    /// Returns the URL only if it is a local path under /Users. Otherwise null.
    /// Prevents open redirect (UI-Spec §4.3).
    /// </summary>
    private string? SanitizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl)) return null;
        if (!Url.IsLocalUrl(returnUrl)) return null;
        if (!returnUrl.StartsWith("/Users", StringComparison.OrdinalIgnoreCase)) return null;
        return returnUrl;
    }

    /// <summary>
    /// Translates API Problem Details into ASP.NET ModelState so the form re-renders
    /// with the same red field-level errors the user would see in Swagger.
    /// </summary>
    private void MapProblemToModelState<T>(ApiResult<T> result, UserFormViewModel vm)
    {
        if (result.StatusCode == 404)
        {
            vm.GeneralError = "Người dùng không tồn tại hoặc đã bị xóa.";
            return;
        }
        if (result.FieldErrors.Count > 0)
        {
            vm.FieldErrors = result.FieldErrors.ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var kv in result.FieldErrors)
            {
                if (UserFormViewModel.ApiFieldToForm.TryGetValue(kv.Key, out var formField))
                {
                    foreach (var msg in kv.Value)
                    {
                        ModelState.AddModelError(formField, msg);
                    }
                }
            }
        }
        vm.GeneralError ??= result.GetDisplayMessage();
    }

    /// <summary>
    /// Same as the overload above but for the quick-create form, which uses its own
    /// view model and therefore its own API-field-to-form mapping.
    /// </summary>
    private void MapProblemToModelState<T>(ApiResult<T> result, QuickCreateUserViewModel vm)
    {
        if (result.FieldErrors.Count > 0)
        {
            vm.FieldErrors = result.FieldErrors.ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var kv in result.FieldErrors)
            {
                if (QuickCreateUserViewModel.ApiFieldToForm.TryGetValue(kv.Key, out var formField))
                {
                    foreach (var msg in kv.Value)
                    {
                        ModelState.AddModelError(formField, msg);
                    }
                }
            }
        }
        vm.GeneralError ??= result.GetDisplayMessage();
    }
}
