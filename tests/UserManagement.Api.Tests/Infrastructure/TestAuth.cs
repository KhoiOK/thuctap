using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using UserManagement.Api.Auth;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// Helpers that produce an authenticated <see cref="HttpClient"/> for the integration
/// tests. The API is fully protected since Phase 1, so every test that calls a
/// business endpoint needs a bearer token.
///
/// The token is issued by the REAL <see cref="ITokenService"/> of the running host,
/// so the tests exercise the same signing/validation path as production - a test
/// double could hide a broken key or a wrong claim layout.
/// </summary>
public static class TestAuth
{
    /// <summary>
    /// The signing key used by the test host. It is a throw-away value: the tests
    /// never talk to a production instance, and a committed key would be exactly the
    /// mistake Phase 1 removes.
    /// </summary>
    public const string SigningKey = "TEST-ONLY-signing-key-do-not-use-in-production-0123456789";

    /// <summary>The issuer the test host uses.</summary>
    public const string Issuer = "user-management-api";

    /// <summary>The audience the test host uses.</summary>
    public const string Audience = "user-management-web";

    /// <summary>
    /// Issues a bearer token for the given role/ownership and returns the raw token
    /// value. The caller puts it on the header of an existing client - the client must
    /// come from <see cref="TestApiFactory.CreateClient"/> so the requests go through
    /// the in-memory test server.
    /// </summary>
    public static string IssueToken(
        IServiceProvider services,
        string role,
        Guid? userId = null,
        Guid? accountId = null)
    {
        var tokens = services.GetRequiredService<ITokenService>();
        var account = new Account
        {
            Id = accountId ?? Guid.NewGuid(),
            Username = $"test-{role.ToLowerInvariant()}",
            UsernameNormalized = $"test-{role.ToLowerInvariant()}",
            PasswordHash = string.Empty,
            Role = role,
            UserId = userId,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        var result = tokens.IssueTokens(account, "test-refresh-token", DateTime.UtcNow.AddDays(1));
        return result.AccessToken;
    }

    /// <summary>
    /// Builds the claims of an administrator that owns the given user record. It is
    /// used by the unit tests that call a controller directly, without the HTTP
    /// pipeline.
    /// </summary>
    public static ClaimsPrincipal AdminPrincipal(Guid? userId = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D")),
            new(ClaimTypes.Name, "test-admin"),
            new(AppClaims.AccountId, Guid.NewGuid().ToString("D")),
            new(ClaimTypes.Role, AppRoles.Admin)
        };

        if (userId is { } id)
        {
            claims.Add(new Claim(AppClaims.UserId, id.ToString("D")));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    /// <summary>
    /// Builds the claims of a regular user that owns the given user record.
    /// </summary>
    public static ClaimsPrincipal UserPrincipal(Guid userId)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D")),
            new(ClaimTypes.Name, "test-user"),
            new(AppClaims.AccountId, Guid.NewGuid().ToString("D")),
            new(AppClaims.UserId, userId.ToString("D")),
            new(ClaimTypes.Role, AppRoles.User)
        };

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }
}
