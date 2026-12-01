using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UserManagement.Web.Services;
using UserManagement.Web.ViewModels.Auth;

namespace UserManagement.Web.Controllers;

/// <summary>
/// The login / logout flow of the web application (Phase 1).
///
/// <para>
/// The web application authenticates against the API (API-14) and keeps the tokens in
/// HTTP-only cookies. The browser's JavaScript never sees them, so an XSS cannot
/// steal the session.
/// </para>
/// </summary>
[Route("Account")]
public class AccountController : Controller
{
    private readonly IAuthApiClient _authApi;
    private readonly IWebSession _session;
    private readonly ILogger<AccountController> _logger;

    public AccountController(
        IAuthApiClient authApi,
        IWebSession session,
        ILogger<AccountController> logger)
    {
        _authApi = authApi;
        _session = session;
        _logger = logger;
    }

    [HttpGet("Login")]
    [AllowAnonymous]
    public IActionResult Login([FromQuery] string? returnUrl)
    {
        if (_session.Current is not null)
        {
            return Redirect(SafeReturnUrl(returnUrl) ?? "/Users");
        }

        return View(new LoginViewModel { ReturnUrl = SafeReturnUrl(returnUrl) });
    }

    [HttpPost("Login")]
    [AllowAnonymous]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel vm, CancellationToken cancellationToken)
    {
        vm.ReturnUrl = SafeReturnUrl(vm.ReturnUrl);

        if (!ModelState.IsValid)
        {
            return View(vm);
        }

        AuthTokenDto? tokens;
        try
        {
            tokens = await _authApi.LoginAsync(vm.Username, vm.Password, cancellationToken);
        }
        catch (ApiTransportException ex)
        {
            vm.ErrorMessage = "Không thể kết nối tới máy chủ API. Vui lòng thử lại sau.";
            _logger.LogWarning(ex, "The login could not reach the API.");
            return View(vm);
        }

        if (tokens is null)
        {
            // The API answers the same for "unknown user" and "wrong password", so the
            // message must not be more specific either.
            vm.ErrorMessage = "Tên đăng nhập hoặc mật khẩu không đúng.";
            return View(vm);
        }

        _session.SignIn(tokens);
        _logger.LogInformation("The account {Username} signed in.", tokens.Username);

        return Redirect(vm.ReturnUrl ?? "/Users");
    }

    [HttpPost("Logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        var context = HttpContext;
        var refreshToken = context?.Request.Cookies[AuthCookieNames.RefreshToken];

        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            await _authApi.LogoutAsync(refreshToken, cancellationToken);
        }

        _session.SignOut();
        _logger.LogInformation("The operator signed out.");

        return Redirect("/Account/Login");
    }

    /// <summary>
    /// Only a local path under /Users is accepted as the return URL - everything else
    /// is dropped, so the login page cannot be used as an open redirect.
    /// </summary>
    private string? SafeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl)) return null;
        if (!Url.IsLocalUrl(returnUrl)) return null;
        if (!returnUrl.StartsWith("/Users", StringComparison.OrdinalIgnoreCase)) return null;
        return returnUrl;
    }
}
