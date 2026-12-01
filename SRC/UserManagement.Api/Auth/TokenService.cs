using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace UserManagement.Api.Auth;

/// <summary>
/// The result of a successful login or refresh.
/// </summary>
public sealed record AuthTokenResult(
    string AccessToken,
    string RefreshToken,
    DateTime AccessTokenExpiresAtUtc,
    DateTime RefreshTokenExpiresAtUtc,
    Guid AccountId,
    string Username,
    string Role,
    Guid? UserId);

/// <summary>
/// Issues and validates the JWT access tokens.
/// </summary>
public interface ITokenService
{
    AuthTokenResult IssueTokens(Account account, string refreshToken, DateTime refreshExpiresAtUtc);

    /// <summary>
    /// Builds the claims principal of an access token. Returns <c>null</c> when the token
    /// is not valid - the caller then answers 401.
    /// </summary>
    ClaimsPrincipal? ValidateAccessToken(string token);
}

/// <summary>
/// HMAC-SHA256 JWT implementation. The signing key comes from the configuration and
/// the application refuses to start when it is missing or shorter than 256 bit.
/// </summary>
public sealed class TokenService : ITokenService
{
    private readonly AuthOptions _options;
    private readonly ILogger<TokenService> _logger;

    public TokenService(IOptions<AuthOptions> options, ILogger<TokenService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public AuthTokenResult IssueTokens(Account account, string refreshToken, DateTime refreshExpiresAtUtc)
    {
        var now = DateTime.UtcNow;
        var expires = now.AddMinutes(_options.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, account.Id.ToString("D")),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(ClaimTypes.NameIdentifier, account.Id.ToString("D")),
            new(ClaimTypes.Name, account.Username),
            new(AppClaims.AccountId, account.Id.ToString("D")),
            new(ClaimTypes.Role, account.Role)
        };

        // The id of the PERSON the account is linked to. It is absent when the account
        // is not linked to a user record (a service account) - such an account owns no
        // user data and the ownership check refuses it.
        if (account.UserId is { } userId)
        {
            claims.Add(new Claim(AppClaims.UserId, userId.ToString("D")));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.JwtSigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now,
            expires: expires,
            signingCredentials: credentials);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        return new AuthTokenResult(
            accessToken,
            refreshToken,
            expires,
            refreshExpiresAtUtc,
            account.Id,
            account.Username,
            account.Role,
            account.UserId);
    }

    public ClaimsPrincipal? ValidateAccessToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.JwtSigningKey));

        var validation = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            ValidAudience = _options.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = ClaimTypes.Role,
            NameClaimType = ClaimTypes.Name
        };

        try
        {
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, validation, out _);
            return principal;
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            // The token is invalid - the caller answers 401. The token itself is never
            // logged: it is a credential.
            _logger.LogInformation("A bearer token was rejected: {Reason}.", ex.GetType().Name);
            return null;
        }
    }
}
