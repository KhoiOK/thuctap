using MongoDB.Driver;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// Data-access contract for the <c>users</c> collection. It replaces the direct
/// <c>DbSet&lt;User&gt;</c> usage of the EF Core version and is the ONLY place where
/// MongoDB queries live - the services never talk to the driver directly.
///
/// The write methods accept an optional <see cref="IClientSessionHandle"/> so the
/// services can group several writes into one transaction (see
/// <see cref="IMongoTransactionRunner"/>). The session is <c>null</c> when the
/// deployment does not support transactions.
/// </summary>
public interface IUserRepository
{
    /// <summary>
    /// Returns the user with the given id, or <c>null</c>. Soft-deleted users are
    /// excluded unless <paramref name="includeDeleted"/> is <c>true</c> (this replaces
    /// the EF Core global query filter).
    /// </summary>
    Task<User?> GetByIdAsync(Guid id, bool includeDeleted = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when an ACTIVE (not soft-deleted) user already uses the given email.
    /// </summary>
    Task<bool> ExistsByEmailAsync(string email, Guid? excludeUserId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when an ACTIVE (not soft-deleted) user already uses the given phone number.
    /// </summary>
    Task<bool> ExistsByPhoneNumberAsync(string phoneNumber, Guid? excludeUserId = null, CancellationToken cancellationToken = default);

    /// <summary>Inserts a new user.</summary>
    Task InsertAsync(User user, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>Replaces the mutable fields of an existing user.</summary>
    Task UpdateAsync(User user, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the user as soft-deleted. Returns false when the user does not exist or is
    /// already soft-deleted.
    /// </summary>
    Task<bool> SoftDeleteAsync(Guid id, DateTime deletedAtUtc, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Undoes a soft-delete: the user becomes active again and the "deletedAt" stamp is
    /// cleared (Phase 2). It is used by the compensation of a failed soft-delete and by
    /// the restore path.
    /// </summary>
    Task<bool> RestoreAsync(Guid id, DateTime deletedAtUtc, IClientSessionHandle? session = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a page of active users matching the given keyword, sorted as requested,
    /// together with the total number of matches.
    /// </summary>
    Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedAsync(
        string? keyword,
        string sortBy,
        string sortOrder,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The paged listing with an optional owner restriction (Phase 1). When
    /// <paramref name="ownerUserId"/> is set, ONLY that user's record is returned - the
    /// restriction is applied in the database, so the pagination stays correct.
    /// </summary>
    Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedAsync(
        string? keyword,
        string sortBy,
        string sortOrder,
        int page,
        int pageSize,
        Guid? ownerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>Counts the active users.</summary>
    Task<long> CountActiveAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a page of the SOFT-DELETED users (Phase 7). The listing is what makes
    /// the restore reachable: without it, a deleted record is invisible and the
    /// restore endpoint could never be called with a known id.
    /// </summary>
    Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedDeletedAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);
}