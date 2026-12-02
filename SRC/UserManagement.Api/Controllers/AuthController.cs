using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UserManagement.Api.Auth;
using UserManagement.Api.DTOs.Auth;

namespace UserManagement.Api.Controllers;

/// <summary>
/// The authentication endpoints (API-14 to API-18).
///
/// <para>
/// These are the ONLY endpoints of the API that are reachable without a token. Every
/// other endpoint requires an authenticated caller.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/auth")]
[Produces("application/json")]
public class AuthController : ControllerBase
{
    private readonly IAuthService _auth;
    private readonly ILogger<AuthController> _logger;

    public AuthController(IAuthService auth, ILogger<AuthController> logger)
    {
        _auth = auth;
        _logger = logger;
    }

    /// <summary>API-14: exchanges the credentials for an access token.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status423Locked)]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _auth.LoginAsync(request.Username, request.Password, cancellationToken);

        if (result.Succeeded && result.Tokens is not null)
        {
            return Ok(ToResponse(result.Tokens));
        }

        // The reason is logged but never returned verbatim: "unknown user" and "wrong
        // password" must be indistinguishable for the caller.
        switch (result.Reason)
        {
            case LoginFailureReason.AccountLocked:
                _logger.LogWarning("A login attempt on a locked account was rejected.");
                return Problem(
                    title: "Tài khoản đang bị khóa.",
                    statusCode: StatusCodes.Status423Locked,
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.17");

            case LoginFailureReason.AccountDisabled:
                _logger.LogWarning("A login attempt on a disabled account was rejected.");
                return Problem(
                    title: "Tài khoản đã bị vô hiệu hóa.",
                    statusCode: StatusCodes.Status403Forbidden,
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.4");

            default:
                if (result.RemainingAttempts > 0 && result.RemainingAttempts <= 3)
                {
                    _logger.LogWarning(
                        "A login failed. {Remaining} attempt(s) left before the account is locked.",
                        result.RemainingAttempts);
                }
                return Problem(
                    title: "Tên đăng nhập hoặc mật khẩu không đúng.",
                    statusCode: StatusCodes.Status401Unauthorized,
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.2");
        }
    }

    /// <summary>API-15: exchanges a refresh token for a new access token.</summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(AuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Refresh(
        [FromBody] RefreshRequest request,
        CancellationToken cancellationToken)
    {
        var tokens = await _auth.RefreshAsync(request.RefreshToken, cancellationToken);
        if (tokens is null)
        {
            return Problem(
                title: "Refresh token không hợp lệ hoặc đã hết hạn.",
                statusCode: StatusCodes.Status401Unauthorized,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.2");
        }

        return Ok(ToResponse(tokens));
    }

    /// <summary>API-16: revokes the refresh token.</summary>
    [HttpPost("logout")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(
        [FromBody] LogoutRequest request,
        CancellationToken cancellationToken)
    {
        await _auth.LogoutAsync(request.RefreshToken, cancellationToken);
        // The logout always answers 204, even when the token was already revoked: the
        // caller wanted it gone, and it is gone.
        return NoContent();
    }

    /// <summary>API-17: the identity of the caller.</summary>
    [HttpGet("me")]
    [Authorize]
    [ProducesResponseType(typeof(CurrentUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public IActionResult Me()
    {
        var accountId = User.GetAccountId();
        var userId = User.GetUserId();

        return Ok(new CurrentUserResponse
        {
            AccountId = accountId ?? Guid.Empty,
            Username = User.Identity?.Name ?? string.Empty,
            Role = User.IsInRole(AppRoles.Admin) ? AppRoles.Admin : AppRoles.User,
            UserId = userId,
            IsAdmin = User.IsInRole(AppRoles.Admin)
        });
    }

    // =================== account administration (admin only) ===================

    /// <summary>API-18: lists the login accounts.</summary>
    [HttpGet("accounts")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(typeof(IReadOnlyList<AccountSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListAccounts(CancellationToken cancellationToken)
    {
        var accounts = await _auth.ListAccountsAsync(cancellationToken);
        return Ok(accounts.Select(Map).ToList());
    }

    /// <summary>API-18a: creates a login account.</summary>
    [HttpPost("accounts")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(typeof(AccountSummaryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateAccount(
        [FromBody] CreateAccountRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var account = await _auth.CreateAccountAsync(
                request.Username, request.Password, request.Role, request.UserId, cancellationToken);

            // The service returns null when the account could not be created
            // (for example when the username is already taken). That is a
            // conflict, not an empty 201.
            if (account is null)
            {
                return Conflict(new ProblemDetails
                {
                    Title = "Tên đăng nhập đã tồn tại.",
                    Status = StatusCodes.Status409Conflict
                });
            }

            return CreatedAtAction(nameof(ListAccounts), Map(account));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new ProblemDetails
            {
                Title = ex.Message,
                Status = StatusCodes.Status409Conflict,
                Type = "https://tools.ietf.org/html/rfc9110#section-15.5.10"
            });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = ex.Message,
                Status = StatusCodes.Status400BadRequest,
                Type = "https://tools.ietf.org/html/rfc9110#section-15.5.1"
            });
        }
    }

    /// <summary>API-18b: updates a login account.</summary>
    [HttpPut("accounts/{id:guid}")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(typeof(AccountSummaryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateAccount(
        Guid id,
        [FromBody] UpdateAccountRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var updated = await _auth.UpdateAccountAsync(
                id, request.Role, request.IsActive, request.NewPassword, cancellationToken);

            if (!updated)
            {
                return NotFound(new ProblemDetails
                {
                    Title = "Tài khoản không tồn tại.",
                    Status = StatusCodes.Status404NotFound,
                    Type = "https://tools.ietf.org/html/rfc9110#section-15.5.5"
                });
            }
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ProblemDetails
            {
                Title = ex.Message,
                Status = StatusCodes.Status400BadRequest,
                Type = "https://tools.ietf.org/html/rfc9110#section-15.5.1"
            });
        }

        var accounts = await _auth.ListAccountsAsync(cancellationToken);
        var account = accounts.FirstOrDefault(a => a.Id == id);
        return Ok(account is null
            ? new AccountSummaryDto { Id = id }
            : Map(account));
    }

    /// <summary>API-18c: deletes a login account.</summary>
    [HttpDelete("accounts/{id:guid}")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteAccount(Guid id, CancellationToken cancellationToken)
    {
        var deleted = await _auth.DeleteAccountAsync(id, cancellationToken);
        if (!deleted)
        {
            return NotFound(new ProblemDetails
            {
                Title = "Tài khoản không tồn tại.",
                Status = StatusCodes.Status404NotFound,
                Type = "https://tools.ietf.org/html/rfc9110#section-15.5.5"
            });
        }
        return NoContent();
    }

    private static AuthTokenResponse ToResponse(AuthTokenResult tokens) => new()
    {
        AccessToken = tokens.AccessToken,
        RefreshToken = tokens.RefreshToken,
        TokenType = "Bearer",
        ExpiresInSeconds = (int)Math.Max(0, (tokens.AccessTokenExpiresAtUtc - DateTime.UtcNow).TotalSeconds),
        ExpiresAtUtc = tokens.AccessTokenExpiresAtUtc,
        AccountId = tokens.AccountId,
        Username = tokens.Username,
        Role = tokens.Role
    };

    private static AccountSummaryDto Map(AccountSummary account) => new()
    {
        Id = account.Id,
        Username = account.Username,
        Role = account.Role,
        UserId = account.UserId,
        IsActive = account.IsActive,
        IsLockedOut = account.IsLockedOut,
        FailedLoginAttempts = account.FailedLoginAttempts,
        CreatedAt = account.CreatedAt
    };
}
