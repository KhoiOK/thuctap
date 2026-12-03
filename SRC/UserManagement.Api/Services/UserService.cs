using System.Text;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.DTOs.Users;
using UserManagement.Api.Entities;
using UserManagement.Api.Exceptions;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Validators;

namespace UserManagement.Api.Services;

/// <summary>
/// Default <see cref="IUserService"/> implementation. Uses the MongoDB repositories.
/// The soft-delete filter that was previously an EF Core global query filter is now
/// applied explicitly inside the repository (see <see cref="UserRepository"/>).
/// </summary>
public class UserService : IUserService
{
    private static readonly HashSet<string> AllowedSortFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "fullName", "email", "createdAt"
    };

    private readonly IUserRepository _users;
    private readonly IIdentityDocumentRepository _documents;
    private readonly IOcrExtractionResultRepository _ocrScans;
    private readonly IDeletedIdentityDocumentRepository _quarantine;
    private readonly IAuditLogRepository _auditLog;
    private readonly IMongoTransactionRunner _transactions;
    private readonly IFileDeletionService _deletions;
    private readonly ICurrentActorAccessor _currentActor;
    private readonly ILogger<UserService> _logger;
    private readonly TimeProvider _time;

    public UserService(
        IUserRepository users,
        IIdentityDocumentRepository documents,
        IOcrExtractionResultRepository ocrScans,
        IDeletedIdentityDocumentRepository quarantine,
        IAuditLogRepository auditLog,
        IMongoTransactionRunner transactions,
        IFileDeletionService deletions,
        ICurrentActorAccessor currentActor,
        ILogger<UserService> logger,
        TimeProvider time)
    {
        _users = users;
        _documents = documents;
        _ocrScans = ocrScans;
        _quarantine = quarantine;
        _auditLog = auditLog;
        _transactions = transactions;
        _deletions = deletions;
        _currentActor = currentActor;
        _logger = logger;
        _time = time;
    }

    // ---------- API-01 List ----------

    public async Task<PagedResultDto<UserListItemDto>> GetPagedAsync(UserListQuery query, CancellationToken cancellationToken)
    {
        var (page, pageSize, sortBy, sortOrder, keyword) = NormalizeQuery(query);

        // The repository already excludes the soft-deleted users (the MongoDB
        // equivalent of the EF Core global query filter).
        //
        // PHASE 1: `OwnerUserId` narrows the result to a single owner. It is set by
        // the controller from the authenticated principal, never from the query string,
        // so a caller cannot widen the scope.
        var (users, totalItems) = await _users.GetPagedAsync(
            keyword, sortBy, sortOrder, page, pageSize, query.OwnerUserId, cancellationToken);

        var totalCount = (int)totalItems;
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)pageSize);

        // The document count of every row of the page is fetched with ONE aggregation
        // (the EF Core version used a JOIN + GROUP BY).
        var counts = await _documents.CountByUsersAsync(users.Select(u => u.Id).ToList(), cancellationToken);

        var items = users
            .Select(u => new UserListItemDto(
                u.Id, u.FullName, u.Email, u.PhoneNumber, u.Gender,
                counts.TryGetValue(u.Id, out var count) ? (int)count : 0,
                u.CreatedAt))
            .ToList();

        return new PagedResultDto<UserListItemDto>(items, page, pageSize, totalCount, totalPages);
    }

    // ---------- API-01b: the soft-deleted listing (Phase 7) ----------

    public async Task<PagedResultDto<DeletedUserListItemDto>> GetPagedDeletedAsync(
        int page, int pageSize, CancellationToken cancellationToken = default)
    {
        // The inputs are clamped exactly like in the active listing, so a caller
        // cannot ask for a page of a million rows.
        var safePage = page < 1 ? 1 : page;
        var safePageSize = pageSize switch
        {
            < 1 => 10,
            > 100 => 100,
            _ => pageSize
        };

        var (users, totalItems) = await _users.GetPagedDeletedAsync(
            safePage, safePageSize, cancellationToken);

        var totalCount = (int)totalItems;
        var totalPages = totalCount == 0 ? 0 : (int)Math.Ceiling(totalCount / (double)safePageSize);

        var items = users
            .Select(u => new DeletedUserListItemDto(
                u.Id, u.FullName, u.Email, u.PhoneNumber, u.CreatedAt, u.DeletedAt))
            .ToList();

        return new PagedResultDto<DeletedUserListItemDto>(items, safePage, safePageSize, totalCount, totalPages);
    }

    private static (int page, int pageSize, string sortBy, string sortOrder, string keyword) NormalizeQuery(UserListQuery query)
    {
        var errors = new Dictionary<string, List<string>>();

        var page = query.Page < 1 ? 1 : query.Page;
        var pageSize = query.PageSize switch
        {
            < 1 => 10,
            > 100 => 100,
            _ => query.PageSize
        };

        var sortBy = (query.SortBy ?? "createdAt").Trim();
        if (!AllowedSortFields.Contains(sortBy))
        {
            errors["sortBy"] = new List<string>
            {
                $"sortBy không hợp lệ. Chỉ chấp nhận: {string.Join(", ", AllowedSortFields)}."
            };
            sortBy = "createdAt";
        }

        var sortOrder = (query.SortOrder ?? "desc").Trim().ToLowerInvariant();
        if (sortOrder is not ("asc" or "desc"))
        {
            errors["sortOrder"] = new List<string> { "sortOrder chỉ chấp nhận 'asc' hoặc 'desc'." };
            sortOrder = "desc";
        }

        var keyword = (query.Keyword ?? string.Empty).Trim();
        if (keyword.Length > 100)
        {
            errors["keyword"] = new List<string> { "Từ khóa tối đa 100 ký tự." };
            keyword = keyword[..100];
        }

        if (errors.Count > 0)
        {
            throw new ValidationException(errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()));
        }

        return (page, pageSize, sortBy, sortOrder, keyword);
    }

    // ---------- API-02 Detail ----------

    public async Task<UserDetailDto> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var user = await _users.GetByIdAsync(id, includeDeleted: false, cancellationToken);

        if (user is null)
        {
            throw new NotFoundException("Người dùng không tồn tại hoặc đã bị xóa.");
        }

        var documents = await _documents.ListByUserAsync(user.Id, cancellationToken);

        return MapToDetail(user, documents);
    }

    // ---------- API-03 Create ----------

    public async Task<UserDetailDto> CreateAsync(UserUpsertRequest request, CancellationToken cancellationToken)
    {
        var (fullName, email, phone) = UserValidator.ValidateAndNormalize(request);

        // Pre-check unique constraints to give a clear 409 instead of a generic one.
        await EnsureEmailAvailableAsync(email, excludeUserId: null, cancellationToken);
        await EnsurePhoneAvailableAsync(phone, excludeUserId: null, cancellationToken);

        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = fullName,
            FullNameSearch = User.BuildFullNameSearch(fullName),
            Email = email,
            PhoneNumber = phone,
            DateOfBirth = request.DateOfBirth,
            Gender = request.Gender,
            Address = request.Address,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        try
        {
            await _users.InsertAsync(user, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // Concurrent insert between our pre-check and the actual write.
            // The global handler converts it to 409.
            throw;
        }

        // The audit entry records the NAMES of the fields that were set - never their
        // values, because the values are the personal data (name, e-mail, phone, ...).
        await _auditLog.WriteAsync(new AuditLogEntry
        {
            Action = "Create",
            EntityType = "User",
            EntityId = user.Id,
            ActorId = _currentActor.Id,
            ActorRole = _currentActor.Role,
            ChangedFields = new[] { "fullName", "email", "phoneNumber", "dateOfBirth", "gender", "address" },
            OccurredAt = user.CreatedAt,
            CorrelationId = _currentActor.CorrelationId
        }, cancellationToken);

        return await GetByIdAsync(user.Id, cancellationToken);
    }

    // ---------- API-04 Update ----------

    public async Task<UserDetailDto> UpdateAsync(Guid id, UserUpsertRequest request, CancellationToken cancellationToken)
    {
        var (fullName, email, phone) = UserValidator.ValidateAndNormalize(request);

        var user = await _users.GetByIdAsync(id, includeDeleted: false, cancellationToken);

        if (user is null)
        {
            throw new NotFoundException("Người dùng không tồn tại hoặc đã bị xóa.");
        }

        await EnsureEmailAvailableAsync(email, excludeUserId: id, cancellationToken);
        await EnsurePhoneAvailableAsync(phone, excludeUserId: id, cancellationToken);

        // The names of the fields whose value actually changes. The audit trail records
        // the names - never the values, because the values are the personal data.
        var changedFields = new List<string>();
        if (!string.Equals(user.FullName, fullName, StringComparison.Ordinal)) changedFields.Add("fullName");
        if (!string.Equals(user.Email, email, StringComparison.Ordinal)) changedFields.Add("email");
        if (!string.Equals(user.PhoneNumber, phone, StringComparison.Ordinal)) changedFields.Add("phoneNumber");
        if (user.DateOfBirth != request.DateOfBirth) changedFields.Add("dateOfBirth");
        if (user.Gender != request.Gender) changedFields.Add("gender");
        if (!string.Equals(user.Address, request.Address, StringComparison.Ordinal)) changedFields.Add("address");

        user.FullName = fullName;
        user.FullNameSearch = User.BuildFullNameSearch(fullName);
        user.Email = email;
        user.PhoneNumber = phone;
        user.DateOfBirth = request.DateOfBirth;
        user.Gender = request.Gender;
        user.Address = request.Address;
        user.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await _users.UpdateAsync(user, cancellationToken: cancellationToken);

        if (changedFields.Count > 0)
        {
            await _auditLog.WriteAsync(new AuditLogEntry
            {
                Action = "Update",
                EntityType = "User",
                EntityId = user.Id,
                ActorId = _currentActor.Id,
                ActorRole = _currentActor.Role,
                ChangedFields = changedFields,
                OccurredAt = user.UpdatedAt!.Value,
                CorrelationId = _currentActor.CorrelationId
            }, cancellationToken);
        }

        return await GetByIdAsync(id, cancellationToken);
    }

    // ---------- API-05 Soft delete ----------

    /// <summary>
    /// Soft-deletes a user and removes their dependents.
    ///
    /// <para>
    /// <b>PHASE 2 - the order of the writes matters.</b> The previous implementation
    /// deleted the identity documents and the OCR scans FIRST and soft-deleted the user
    /// LAST. On a MongoDB deployment without transaction support that is a data-loss
    /// bug: if the last write failed, the CCCD data of a person whose record was still
    /// active had already been destroyed, and there was no way to get it back - the
    /// compensating block only wrote a warning to the log.
    /// </para>
    ///
    /// <para>
    /// The new order is the opposite:
    /// </para>
    /// <list type="number">
    /// <item>
    /// The user is marked as deleted. This is the single authoritative write: from this
    /// moment on the record is invisible to every normal query, so nothing can be added
    /// to or read from it.
    /// </item>
    /// <item>
    /// The dependents are MOVED to the quarantine (not destroyed). The move is
    /// reversible, so a failure of the following step can be undone.
    /// </item>
    /// <item>
    /// The OCR scans are removed. They are a by-product (the raw OCR result and the
    /// uploaded images), they are not the identity document, and the BR-15 retention
    /// rule already defines their lifetime.
    /// </item>
    /// </list>
    ///
    /// <para>
    /// When the deployment supports transactions (a replica set or a sharded cluster),
    /// the whole thing runs in one transaction and the compensation is not needed. On a
    /// standalone server the compensation runs: the user is un-marked and the
    /// quarantined documents are restored, so a partial failure leaves the data exactly
    /// as it was before the call.
    /// </para>
    /// </summary>
    public async Task<bool> SoftDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var user = await _users.GetByIdAsync(id, includeDeleted: false, cancellationToken);

        if (user is null)
        {
            return false;
        }

        // Collect the Cloudinary public ids to delete after the database commit.
        var documents = await _documents.ListByUserAsync(user.Id, cancellationToken);
        var imagePublicIds = documents
            .SelectMany(d => new[] { d.FrontImagePublicId, d.BackImagePublicId }
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!))
            .ToList();

        var deletedAt = _time.GetUtcNow().UtcDateTime;

        // The state of every step, so the compensation knows exactly what to undo.
        var userMarked = false;
        var documentsQuarantined = false;
        var scansDeleted = false;

        try
        {
            await _transactions.ExecuteAsync(async (session, ct) =>
            {
                // STEP 1 - the authoritative write. The user becomes invisible. If
                // everything after this fails, the compensation puts it back.
                userMarked = await _users.SoftDeleteAsync(user.Id, deletedAt, session, ct);

                // STEP 2 - the dependents are quarantined. The move is reversible.
                await _quarantine.QuarantineByUserAsync(
                    user.Id, deletedAt, "User soft-deleted", session, ct);
                documentsQuarantined = true;

                // STEP 3 - the OCR scans are removed. The SQL Server schema used
                // ON DELETE NO_ACTION, so the records must be removed explicitly.
                await _ocrScans.DeleteByUserAsync(user.Id, session, ct);
                scansDeleted = true;
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            // The transaction (if there was one) was rolled back by the driver, so
            // nothing was changed. On a standalone server the writes that already
            // happened must be undone.
            await CompensateSoftDeleteAsync(
                user.Id, deletedAt, userMarked, documentsQuarantined, scansDeleted, ex, cancellationToken);

            throw;
        }

        // The audit entry is written after the data change, so it documents a state that
        // really exists. It contains no personal data - only the id of the record.
        await _auditLog.WriteAsync(new AuditLogEntry
        {
            Action = "Delete",
            EntityType = "User",
            EntityId = user.Id,
            ActorId = _currentActor.Id,
            ActorRole = _currentActor.Role,
            OccurredAt = deletedAt,
            Detail = $"Soft-delete. {documents.Count} identity document(s) quarantined."
        }, cancellationToken);

        // Best-effort asset cleanup. Failures are logged but do not fail the operation (BR-05).
        // The images are deleted AFTER the database change: the database is the source
        // of truth, and an image that survives is recoverable while a database row that
        // is gone is not.
        //
        // Phase 6: the deletion goes through the durable queue. A Cloudinary outage
        // during a soft-delete used to leave a permanent copy of the identity
        // documents on the CDN with nothing pointing at it; now it leaves a retry
        // record that the background job discharges.
        try
        {
            await _deletions.DeleteManyAsync(
                imagePublicIds,
                FileDeletionService.ReasonUserSoftDelete,
                user.Id,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "The assets of the soft-deleted user {UserId} could not be queued for deletion.",
                user.Id);
        }

        return userMarked;
    }

    /// <summary>
    /// Undoes a partially applied soft-delete. It runs only on a deployment without
    /// transaction support - with a transaction the driver has already rolled back.
    ///
    /// <para>
    /// The steps are undone in the reverse order of the forward path, so that the data
    /// is consistent at every moment of the compensation too.
    /// </para>
    /// </summary>
    private async Task CompensateSoftDeleteAsync(
        Guid userId,
        DateTime deletedAt,
        bool userMarked,
        bool documentsQuarantined,
        bool scansDeleted,
        Exception cause,
        CancellationToken cancellationToken)
    {
        if (!userMarked && !documentsQuarantined && !scansDeleted)
        {
            // Nothing was written - there is nothing to undo.
            return;
        }

        _logger.LogError(cause,
            "The soft-delete of user {UserId} failed on a MongoDB deployment without transaction support. " +
            "The partial change is being undone.",
            userId);

        // The OCR scans are gone for good - there is no cheap way to restore them, and
        // they are a by-product. Their loss is logged.
        if (scansDeleted)
        {
            _logger.LogWarning(
                "The OCR scan history of user {UserId} was removed by the failed soft-delete and could not be restored.",
                userId);
        }

        try
        {
            if (documentsQuarantined)
            {
                var restored = await _quarantine.RestoreByUserAsync(userId, session: null, cancellationToken);
                _logger.LogInformation("{Count} identity document(s) of user {UserId} were restored.", restored, userId);
            }

            if (userMarked)
            {
                await _users.RestoreAsync(userId, deletedAt, session: null, cancellationToken);
                _logger.LogInformation("User {UserId} was restored to the active state.", userId);
            }
        }
        catch (Exception compensationError)
        {
            // The compensation itself failed. This is the worst case: the data is in an
            // intermediate state and a human has to look at it. The message names the
            // exact records so that the operator can act.
            _logger.LogCritical(compensationError,
                "The COMPENSATION of the failed soft-delete of user {UserId} failed as well. " +
                "The record is in an intermediate state: isDeleted={IsDeleted}, documents quarantined={Quarantined}. " +
                "Restore them by hand: set isDeleted=false on the user and move the documents of user {UserId} " +
                "out of the '{Collection}' collection.",
                userId, userMarked, documentsQuarantined, userId,
                MongoDbContext.DeletedIdentityDocumentsCollection);
        }
    }

    // ---------- API-06 Restore (Phase 2) ----------

    /// <summary>
    /// Restores a soft-deleted user. The user becomes active again and the identity
    /// documents that were quarantined by the soft-delete are put back.
    ///
    /// <para>
    /// This is the counterpart of the soft-delete and it exists because the soft-delete
    /// is now <b>reversible</b>: the dependents are moved to the quarantine instead of
    /// being destroyed. Before Phase 2 a deleted person was gone for good - there was
    /// nothing left to restore.
    /// </para>
    ///
    /// <para>
    /// The OCR scan history is NOT restored: it was removed by the soft-delete and the
    /// raw OCR results are not worth keeping beyond their retention period.
    /// </para>
    /// </summary>
    public async Task<bool> RestoreAsync(Guid id, CancellationToken cancellationToken)
    {
        var user = await _users.GetByIdAsync(id, includeDeleted: true, cancellationToken);

        if (user is null || !user.IsDeleted)
        {
            return false;
        }

        var restoredAt = _time.GetUtcNow().UtcDateTime;

        var userRestored = false;
        var documentsRestored = 0;

        await _transactions.ExecuteAsync(async (session, ct) =>
        {
            // STEP 1 - the documents go back first. The user stays invisible until the
            // data is complete, so a failure in the middle does not expose a person
            // whose CCCD is missing.
            documentsRestored = await _quarantine.RestoreByUserAsync(id, session, ct);

            // STEP 2 - the user becomes visible.
            userRestored = await _users.RestoreAsync(id, restoredAt, session, ct);
        }, cancellationToken);

        if (!userRestored)
        {
            // The user was restored by nobody - the operation is a no-op.
            return false;
        }

        await _auditLog.WriteAsync(new AuditLogEntry
        {
            Action = "Restore",
            EntityType = "User",
            EntityId = id,
            ActorId = _currentActor.Id,
            ActorRole = _currentActor.Role,
            OccurredAt = restoredAt,
            Detail = $"Restored. {documentsRestored} identity document(s) recovered.",
            CorrelationId = _currentActor.CorrelationId
        }, cancellationToken);

        return true;
    }

    // ---------- Helpers ----------

    private async Task EnsureEmailAvailableAsync(string email, Guid? excludeUserId, CancellationToken cancellationToken)
    {
        // BR-01: uniqueness applies to ACTIVE (not soft-deleted) users only.
        if (await _users.ExistsByEmailAsync(email, excludeUserId, cancellationToken))
        {
            throw new ConflictException("email", "Email đã được sử dụng bởi người dùng khác.");
        }
    }

    private async Task EnsurePhoneAvailableAsync(string phone, Guid? excludeUserId, CancellationToken cancellationToken)
    {
        // BR-02: uniqueness applies to ACTIVE (not soft-deleted) users only.
        if (await _users.ExistsByPhoneNumberAsync(phone, excludeUserId, cancellationToken))
        {
            throw new ConflictException("phoneNumber", "Số điện thoại đã được sử dụng bởi người dùng khác.");
        }
    }

    private static UserDetailDto MapToDetail(User user, IReadOnlyList<IdentityDocument> documents)
    {
        var docs = documents
            .OrderBy(d => d.DocumentType)
            .Select(d => new IdentityDocumentListItemDto(
                d.Id,
                d.DocumentType,
                d.DocumentNumber,
                d.IssuedDate,
                d.ExpiryDate,
                !string.IsNullOrWhiteSpace(d.BackImagePublicId),
                FrontImageUrl: BuildImageUrl(user.Id, d.Id, "front"),
                BackImageUrl: string.IsNullOrWhiteSpace(d.BackImagePublicId) ? null : BuildImageUrl(user.Id, d.Id, "back"),
                d.CreatedAt,
                d.UpdatedAt))
            .ToList();

        return new UserDetailDto(
            user.Id,
            user.FullName,
            user.Email,
            user.PhoneNumber,
            user.DateOfBirth,
            user.Gender,
            user.Address,
            user.CreatedAt,
            user.UpdatedAt,
            docs);
    }

    private static string BuildImageUrl(Guid userId, Guid documentId, string side)
    {
        // Relative URL only - never expose the physical file path. The frontend proxies this
        // through its own controller that calls API-10. We keep the contract from API-Spec.
        return $"/api/v1/users/{userId}/identity-documents/{documentId}/images/{side}";
    }
}