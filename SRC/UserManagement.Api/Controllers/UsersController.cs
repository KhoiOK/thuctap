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
    private readonly IIdempotencyService _idempotency;
    private readonly IdempotencyOptions _idempotencyOptions;
    private readonly ILogger<UsersController> _logger;

    public UsersController(
        IUserService users,
        IIdempotencyService idempotency,
        Microsoft.Extensions.Options.IOptions<IdempotencyOptions> idempotencyOptions,
        ILogger<UsersController> logger)
    {
        _users = users;
        _idempotency = idempotency;
        _idempotencyOptions = idempotencyOptions.Value;
        _logger = logger;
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

    // API-01b
    //
    // The soft-deleted users (Phase 7). ADMIN ONLY: the listing holds the records
    // that were deleted, and it is what makes the restore reachable.
    [HttpGet("deleted")]
    [Authorize(Policy = AppPolicies.AdminOnly)]
    [ProducesResponseType(typeof(PagedResultDto<DeletedUserListItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResultDto<DeletedUserListItemDto>>> ListDeleted(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var result = await _users.GetPagedDeletedAsync(page, pageSize, cancellationToken);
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
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["body"] = new[] { "Request body is required." }
            });
        }

        // The idempotency key is validated BEFORE anything else: an invalid key
        // is a client mistake and must not create a record.
        var key = IdempotencyOptions.ValidateKey(idempotencyKey, _idempotencyOptions.MaxKeyLength);
        const string operation = "user.create";

        // A replay: the same key was already used. The stored answer is returned
        // instead of creating a SECOND record. This is what makes a retry after
        // a network timeout safe.
        var replay = await _idempotency.TryGetAsync(key, operation, cancellationToken);
        if (replay is not null && Guid.TryParse(replay.ResourceId, out var replayedId))
        {
            _logger.LogInformation(
                "The create of the user was replayed from the idempotency key (user {UserId}).",
                replayedId);

            var replayed = await _users.GetByIdAsync(replayedId, cancellationToken);
            if (replayed is not null)
            {
                return CreatedAtRoute("GetUserById", new { id = replayed.Id }, replayed);
            }

            // The record is gone (it was deleted in the meantime). The key is
            // still spent, so the request is treated as a fresh one - but the
            // stale key must not point at a record that does not exist.
            _logger.LogWarning(
                "The idempotency key points at the user {UserId}, which no longer exists.",
                replayedId);
        }

        var created = await _users.CreateAsync(request, cancellationToken);

        // The answer is stored so that a later retry of the same key replays it.
        await _idempotency.TryStoreAsync(
            key,
            operation,
            StatusCodes.Status201Created,
            created.Id.ToString(),
            cancellationToken);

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
