using Microsoft.AspNetCore.Mvc;
using UserManagement.Api.Auth;

namespace UserManagement.Api.Controllers;

/// <summary>
/// The base of the API controllers. It centralizes the ownership check so every
/// controller enforces it the same way.
/// </summary>
public abstract class AppControllerBase : ControllerBase
{
    /// <summary>The id of the person the caller owns (null for a service account).</summary>
    protected Guid? CallerUserId => User.GetUserId();

    /// <summary>True when the caller is an administrator.</summary>
    protected bool CallerIsAdmin => User.IsInRole(AppRoles.Admin);

    /// <summary>
    /// True when the caller may access the data of the given user.
    /// An admin may access every user; a regular user only its own.
    /// </summary>
    protected bool CallerOwns(Guid userId)
    {
        if (CallerIsAdmin)
        {
            return true;
        }

        var own = CallerUserId;
        return own is not null && own.Value == userId;
    }

    /// <summary>
    /// Throws a <see cref="Exceptions.NotFoundException"/> when the caller does not own
    /// the given user.
    ///
    /// <para>
    /// The answer is 404 and not 403 on purpose: telling the caller that the resource
    /// EXISTS but is forbidden turns the endpoint into an enumeration oracle, which
    /// would leak the number of users and their ids.
    /// </para>
    /// </summary>
    protected void EnsureCallerOwns(Guid userId)
    {
        if (!CallerOwns(userId))
        {
            throw new Exceptions.NotFoundException("Người dùng không tồn tại hoặc đã bị xóa.");
        }
    }
}
