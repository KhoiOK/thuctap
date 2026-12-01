using Microsoft.AspNetCore.Authorization;

namespace UserManagement.Api.Auth;

/// <summary>
/// The requirement of the "own resource" policy: the caller must be the owner of the
/// resource that the route addresses.
/// </summary>
public sealed class OwnershipRequirement : IAuthorizationRequirement
{
}

/// <summary>
/// Checks that the authenticated caller owns the user that the route addresses.
///
/// <para>
/// The route of every user-scoped endpoint carries the <c>userId</c>
/// (<c>/api/v1/users/{userId}/...</c>). The rule is:
/// </para>
/// <list type="bullet">
/// <item>an <b>Admin</b> may access every user's data;</item>
/// <item>a <b>User</b> may access only the data of the account it belongs to;</item>
/// <item>an account that is not linked to a user record (<c>UserId == null</c>) may
/// access nothing - it has no data of its own.</item>
/// </list>
///
/// <para>
/// This closes the hole that made the image endpoint a capability URL: knowing a
/// <c>userId</c> + <c>documentId</c> is not enough any more, the caller must also be
/// that user (or an admin).
/// </para>
/// </summary>
public sealed class OwnershipAuthorizationHandler : AuthorizationHandler<OwnershipRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        OwnershipRequirement requirement)
    {
        if (context.User.IsInRole(AppRoles.Admin))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var callerId = context.User.GetAccountId();
        if (callerId is null)
        {
            // No identity in the token - the requirement cannot be satisfied.
            return Task.CompletedTask;
        }

        var routeUserId = ResolveRouteUserId(context.Resource);
        if (routeUserId is null)
        {
            // The route does not carry a user id. The requirement cannot be evaluated,
            // so it FAILS - a handler must never silently succeed on a route it does
            // not understand.
            return Task.CompletedTask;
        }

        // The id of the PERSON the caller owns. It is the id in the route, so it is
        // the id of the `users` collection - not the id of the login account.
        var callerUserId = context.User.GetUserId();
        if (callerUserId is null)
        {
            // The account is not linked to a person (a service account). It owns no
            // user data, so it may access nothing.
            return Task.CompletedTask;
        }

        if (routeUserId == callerUserId.Value)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads the route value of <c>userId</c> from the HTTP context.
    /// </summary>
    private static Guid? ResolveRouteUserId(object? resource)
    {
        if (resource is not HttpContext httpContext)
        {
            return null;
        }

        var routeValue = httpContext.Request.RouteValues.TryGetValue("userId", out var raw)
            ? raw
            : null;

        return routeValue is Guid id ? id : null;
    }
}
