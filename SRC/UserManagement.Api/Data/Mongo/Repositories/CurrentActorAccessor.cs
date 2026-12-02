using System.Security.Claims;
using MongoDB.Driver;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// The identity of the caller of the current request (Phase 2).
///
/// <para>
/// The services need to know WHO performed a write operation, because the audit trail
/// has to answer "who deleted this person?". The alternative - passing the actor id
/// through every service method - would change the signature of every method and
/// every call site, and the controllers would all have to extract the claims
/// themselves. The accessor keeps that concern in one place.
/// </para>
///
/// <para>
/// The accessor is registered as a <b>scoped</b> service, so it reads the claims of
/// the request that is being handled. Outside of a request (a background job, a test)
/// it returns an empty actor, which the audit log records as "System".
/// </para>
/// </summary>
public interface ICurrentActorAccessor
{
    /// <summary>The id of the caller, or <c>null</c> when the operation is not performed by a user.</summary>
    Guid? Id { get; }

    /// <summary>The role of the caller, or <c>null</c>.</summary>
    string? Role { get; }

    /// <summary>
    /// The correlation id of the current request, used to link the audit entry to the
    /// application log lines of the same operation.
    /// </summary>
    string? CorrelationId { get; }
}

/// <summary>
/// Default <see cref="ICurrentActorAccessor"/> implementation. It reads the claims of
/// the current <see cref="ClaimsPrincipal"/>.
/// </summary>
public sealed class CurrentActorAccessor : ICurrentActorAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrentActorAccessor(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public Guid? Id
    {
        get
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal is null)
            {
                return null;
            }

            // The account id identifies the ACTOR (the login that performed the
            // operation). The user id identifies the PERSON the operation acts on -
            // they are different ids, and the audit trail records both (the actor here,
            // the entity id in the entry).
            var raw = principal.FindFirst(Auth.AppClaims.AccountId)?.Value
                      ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            return Guid.TryParse(raw, out var id) ? id : null;
        }
    }

    public string? Role
    {
        get
        {
            var principal = _httpContextAccessor.HttpContext?.User;
            if (principal is null)
            {
                return null;
            }

            if (principal.IsInRole(Auth.AppRoles.Admin))
            {
                return Auth.AppRoles.Admin;
            }

            if (principal.IsInRole(Auth.AppRoles.User))
            {
                return Auth.AppRoles.User;
            }

            return null;
        }
    }

    public string? CorrelationId
        => _httpContextAccessor.HttpContext?.TraceIdentifier;
}
