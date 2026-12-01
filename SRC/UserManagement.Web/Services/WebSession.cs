using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Security.Claims;

namespace UserManagement.Web.Services;

/// <summary>
/// The identity of the signed-in operator, as the Web application sees it.
/// </summary>
public sealed record WebSession(
    Guid AccountId,
    string Username,
    string Role,
    Guid? UserId)
{
    public bool IsAdmin => string.Equals(Role, "Admin", StringComparison.OrdinalIgnoreCase);

    /// <summary>The initials shown in the avatar of the sidebar.</summary>
    public string Initials
    {
        get
        {
            var parts = Username.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return "?";
            }

            if (parts.Length == 1)
            {
                return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
            }

            return string.Concat(
                parts[0][..1].ToUpperInvariant(),
                parts[^1][..1].ToUpperInvariant());
        }
    }
}

/// <summary>
/// Reads and writes the session of the operator. The session lives in an encrypted,
/// HTTP-only cookie, so the browser cannot read the token and a XSS cannot steal it
/// with <c>document.cookie</c>.
/// </summary>
public interface IWebSession
{
    /// <summary>The session of the current request, or <c>null</c> when nobody is signed in.</summary>
    WebSession? Current { get; }

    /// <summary>Stores the tokens and signs the operator in.</summary>
    void SignIn(AuthTokenDto tokens);

    /// <summary>Removes the tokens and signs the operator out.</summary>
    void SignOut();
}

/// <summary>
/// The default <see cref="IWebSession"/>: an encrypted cookie plus two HTTP-only
/// cookies that carry the tokens to the API.
/// </summary>
public sealed class CookieWebSession : IWebSession
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CookieWebSession(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public WebSession? Current
    {
        get
        {
            var context = _httpContextAccessor.HttpContext;
            if (context is null)
            {
                return null;
            }

            var principal = context.User;
            if (principal?.Identity?.IsAuthenticated != true)
            {
                return null;
            }

            var accountId = Guid.TryParse(
                principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : Guid.Empty;

            var userId = Guid.TryParse(
                principal.FindFirst("uid")?.Value, out var uid) ? uid : (Guid?)null;

            return new WebSession(
                accountId,
                principal.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty,
                principal.FindFirst(ClaimTypes.Role)?.Value ?? "User",
                userId);
        }
    }

    public void SignIn(AuthTokenDto tokens)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return;
        }

        // The identity cookie carries the CLAIMS, not the token. It is encrypted and
        // HTTP-only, so the browser cannot read it.
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, tokens.AccountId.ToString("D")),
            new(ClaimTypes.Name, tokens.Username),
            new(ClaimTypes.Role, tokens.Role)
        };

        if (tokens.UserId is { } userId)
        {
            claims.Add(new Claim("uid", userId.ToString("D")));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        context.User = new ClaimsPrincipal(identity);

        context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = false });

        WriteTokenCookies(context, tokens);
    }

    public void SignOut()
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return;
        }

        context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

        DeleteTokenCookies(context);
    }

    private static void WriteTokenCookies(HttpContext context, AuthTokenDto tokens)
    {
        var secure = context.Request.IsHttps;

        // The access token expires with the token itself.
        context.Response.Cookies.Append(
            AuthCookieNames.AccessToken,
            tokens.AccessToken,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = secure,
                SameSite = SameSiteMode.Strict,
                IsEssential = true,
                Expires = tokens.ExpiresAtUtc
            });

        // The refresh token is longer-lived.
        var refreshExpiry = tokens.ExpiresAtUtc.AddDays(7);
        context.Response.Cookies.Append(
            AuthCookieNames.RefreshToken,
            tokens.RefreshToken,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = secure,
                SameSite = SameSiteMode.Strict,
                IsEssential = true,
                Expires = refreshExpiry
            });
    }

    private static void DeleteTokenCookies(HttpContext context)
    {
        var secure = context.Request.IsHttps;

        foreach (var name in new[] { AuthCookieNames.AccessToken, AuthCookieNames.RefreshToken })
        {
            context.Response.Cookies.Delete(name, new CookieOptions
            {
                HttpOnly = true,
                Secure = secure,
                SameSite = SameSiteMode.Strict,
                IsEssential = true
            });
        }
    }
}
