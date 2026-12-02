using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UserManagement.Api.Auth;
using UserManagement.Api.DTOs.Users;
using UserManagement.Api.Exceptions;
using UserManagement.Api.Services;

namespace UserManagement.Api.Controllers;

/// <summary>
/// Implements API-01 through API-05 from <c>API-Spec.md</c>. Identity-document endpoints
/// are added in Phase 4.
///
/// <para>
/// <b>Authorization (Phase 1).</b> Every endpoint requires an authenticated caller.
/// A <b>User</b> may only see and modify the records it owns; an <b>Admin</b> may
/// manage every user. The ownership check lives in <see cref="AppControllerBase"/> and
/// is applied on EVERY route that carries a user id - the id in the URL is never
/// trusted on its own.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/users")]
[Produces("application/json")]
[Authorize(Policy = AppPolicies.Authenticated)]
[EnableRateLimiting(RateLimitPolicies.Api)]
public class UsersController : AppControllerBase
{
    private readonly IUserService _users;

    public UsersController(IUserService users)
    {
        _users = users;
    }

    // API-01
    //
    // A regular user only ever sees ITS OWN record, so the query is narrowed to it.
    // An admin sees everybody.
    [HttpGet]
    [ProducesResponseType(typeof(PagedResultDto<UserListItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PagedResultDto<UserListItemDto>>> List(
        [FromQuery] UserListQuery query,
        CancellationToken cancellationToken)
    {
        // A non-admin has exactly one record at its disposal. The filter is applied
        // server-side so the pagination stays correct (page 2 of a one-page result is
        // empty, not an error).
        var scoped = query;
        if (!CallerIsAdmin)
        {
            var ownId = CallerUserId;
            if (ownId is null)
            {
                // The account is not linked to a person - it owns no user data at all.
                return Ok(new PagedResultDto<UserListItemDto>(
                    new List<UserListItemDto>(), 1, query.PageSize <= 0 ? 10 : query.PageSize, 0, 0));
            }

            scoped = new UserListQuery
            {
                Keyword = query.Keyword,
                Page = query.Page,
                PageSize = query.PageSize,
                SortBy = query.SortBy,
                SortOrder = query.SortOrder,
                OwnerUserId = ownId.Value
            };
        }

        var result = await _users.GetPagedAsync(scoped, cancellationToken);
        return Ok(result);
    }

    // API-02
    [HttpGet("{id:guid}", Name = "GetUserById")]
    [ProducesResponseType(typeof(UserDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UserDetailDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        EnsureCallerOwns(id);
        var result = await _users.GetByIdAsync(id, cancellationToken);
        return Ok(result);
    }

    // API-03
    //
    // Creating a user is an ADMIN operation: a regular user cannot create a second
    // person (it would be a person it does not own, and it would break the "one user
    // per account" model that the ownership check relies on).
    [HttpPost]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(typeof(UserDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserDetailDto>> Create(
        [FromBody] UserUpsertRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["body"] = new[] { "Request body is required." }
            });
        }

        var created = await _users.CreateAsync(request, cancellationToken);
        return CreatedAtRoute("GetUserById", new { id = created.Id }, created);
    }

    // API-04
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(UserDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserDetailDto>> Update(
        Guid id,
        [FromBody] UserUpsertRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["body"] = new[] { "Request body is required." }
            });
        }

        // A user may edit its own record; an admin may edit any record.
        EnsureCallerOwns(id);

        var updated = await _users.UpdateAsync(id, request, cancellationToken);
        return Ok(updated);
    }

    // API-05
    //
    // The deletion of a person is an ADMIN operation. A regular user can only delete
    // its own account, and that is handled by the "delete my own account" endpoint of
    // the account controller - not here.
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var ok = await _users.SoftDeleteAsync(id, cancellationToken);
        if (!ok)
        {
            throw new NotFoundException("Người dùng không tồn tại hoặc đã bị xóa.");
        }
        return NoContent();
    }

    // API-06 (Phase 2)
    //
    // The restore of a soft-deleted person. It is an ADMIN operation, because the
    // soft-delete is an ADMIN operation too.
    //
    // The restore works because the soft-delete is now reversible: the identity
    // documents of the deleted person are quarantined instead of being destroyed, and
    // this endpoint puts them back.
    [HttpPost("{id:guid}/restore")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken)
    {
        var ok = await _users.RestoreAsync(id, cancellationToken);
        if (!ok)
        {
            throw new NotFoundException("Người dùng không tồn tại hoặc chưa bị xóa.");
        }
        return NoContent();
    }
}
