using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace UserManagement.Api.Auth;

/// <summary>
/// The JWT bearer authentication handler. It validates the signature, the issuer, the
/// audience and the lifetime of the token, and turns it into a
/// <see cref="ClaimsPrincipal"/>.
/// </summary>
public sealed class JwtBearerHandler : AuthenticationHandler<JwtBearerOptions>
{
    private readonly ITokenService _tokens;

    public JwtBearerHandler(
        IOptionsMonitor<JwtBearerOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ITokenService tokens)
        : base(options, logger, encoder)
    {
        _tokens = tokens;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // The header is the standard one, but a query string ("?access_token=") is also
        // accepted for the file endpoints - a browser cannot set a header on an <img>.
        string? token = null;
        var header = Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(header)
            && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = header["Bearer ".Length..].Trim();
        }

        if (string.IsNullOrEmpty(token))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var principal = _tokens.ValidateAccessToken(token);
        if (principal is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("The bearer token is invalid or has expired."));
        }

        var identity = new ClaimsIdentity(principal.Claims, Scheme.Name);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

/// <summary>
/// The options of the JWT bearer scheme.
/// </summary>
public sealed class JwtBearerOptions : AuthenticationSchemeOptions
{
    /// <summary>The name of the scheme ("Bearer").</summary>
    public const string SchemeName = "Bearer";
}
