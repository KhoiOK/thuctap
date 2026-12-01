using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace UserManagement.Api.Auth;

/// <summary>
/// The role names used by the whole system. They are constants (not free-form strings)
/// so a typo cannot silently create a role that nothing checks.
/// </summary>
public static class AppRoles
{
    /// <summary>Full access: manages every user and every identity document.</summary>
    public const string Admin = "Admin";

    /// <summary>
    /// A regular account. It may only read and modify the data it owns - the
    /// authorization policies enforce that per request.
    /// </summary>
    public const string User = "User";

    public static bool IsAdmin(ClaimsPrincipal principal)
        => principal.IsInRole(Admin);
}

/// <summary>
/// The policy names used by the controllers. Keeping them in one place makes the
/// authorization surface reviewable.
/// </summary>
public static class AppPolicies
{
    /// <summary>Any authenticated account.</summary>
    public const string Authenticated = "Authenticated";

    /// <summary>Administrator only.</summary>
    public const string AdminOnly = "AdminOnly";

    /// <summary>
    /// The caller may access the resource identified by the route. The check itself is
    /// done by <see cref="OwnershipAuthorizationHandler"/>, which compares the route's
    /// user id with the id in the token.
    /// </summary>
    public const string OwnResource = "OwnResource";
}

/// <summary>
/// The name of the claim that carries the id of the account the token belongs to. It
/// is the id of the <c>users</c> collection, so "my own data" is well defined even
/// before the user record exists.
/// </summary>
public static class AppClaims
{
    /// <summary>The id of the <b>login account</b> the token belongs to.</summary>
    public const string AccountId = "aid";

    /// <summary>
    /// The id of the <c>users</c> record the account is linked to. This is the id that
    /// appears in the routes (<c>/api/v1/users/{userId}/...</c>) and therefore the id the
    /// ownership check compares against. It is absent when the account is not linked to
    /// a person (a service account) - such an account owns no data.
    /// </summary>
    public const string UserId = "uid";

    public const string Role = "role";
}

/// <summary>
/// Builds the <see cref="ClaimsPrincipal"/> of an authenticated request from the
/// token. Kept in one place so the API and the Web layer agree on the claim layout.
/// </summary>
public static class ClaimsPrincipalExtensions
{
    /// <summary>The id of the account behind the request, or <c>null</c>.</summary>
    public static Guid? GetAccountId(this ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst(AppClaims.AccountId)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        return Guid.TryParse(raw, out var id) ? id : null;
    }

    /// <summary>
    /// The id of the <c>users</c> record the caller owns, or <c>null</c> when the
    /// account is not linked to a person.
    /// </summary>
    public static Guid? GetUserId(this ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst(AppClaims.UserId)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    public static bool IsAdmin(this ClaimsPrincipal principal)
        => principal.IsInRole(AppRoles.Admin);
}
