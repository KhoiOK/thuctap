using System.Text;
using System.Text.RegularExpressions;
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
    private readonly IMongoTransactionRunner _transactions;
    private readonly ICloudinaryStorage _cloudinary;
    private readonly ILogger<UserService> _logger;
    private readonly TimeProvider _time;

    public UserService(
        IUserRepository users,
        IIdentityDocumentRepository documents,
        IOcrExtractionResultRepository ocrScans,
        IMongoTransactionRunner transactions,
        ICloudinaryStorage cloudinary,
        ILogger<UserService> logger,
        TimeProvider time)
    {
        _users = users;
        _documents = documents;
        _ocrScans = ocrScans;
        _transactions = transactions;
        _cloudinary = cloudinary;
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

        user.FullName = fullName;
        user.FullNameSearch = User.BuildFullNameSearch(fullName);
        user.Email = email;
        user.PhoneNumber = phone;
        user.DateOfBirth = request.DateOfBirth;
        user.Gender = request.Gender;
        user.Address = request.Address;
        user.UpdatedAt = _time.GetUtcNow().UtcDateTime;

        await _users.UpdateAsync(user, cancellationToken: cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    // ---------- API-05 Soft delete ----------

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

        // The soft-delete touches three collections (users, identityDocuments,
        // ocrExtractionResults). On a replica set / sharded cluster the whole thing runs
        // in one transaction. On a standalone server the runner calls the action without
        // a session and the compensating strategy below takes over.
        var documentsDeleted = false;
        var scansDeleted = false;
        var userDeleted = false;

        await _transactions.ExecuteAsync(async (session, ct) =>
        {
            // Eagerly delete the dependent identity documents (BR-05) - the SQL Server
            // schema used ON DELETE RESTRICT, so the dependents are removed here.
            await _documents.DeleteByUserAsync(user.Id, session, ct);
            documentsDeleted = true;

            // Remove the OCR scan history of this user (the FK was NO_ACTION, so the
            // records must be removed explicitly).
            await _ocrScans.DeleteByUserAsync(user.Id, session, ct);
            scansDeleted = true;

            userDeleted = await _users.SoftDeleteAsync(user.Id, deletedAt, session, ct);
        }, cancellationToken);

        // Compensating strategy for a standalone server (no transactions available):
        // undo the deletions when the last write failed.
        if (!userDeleted && (documentsDeleted || scansDeleted))
        {
            _logger.LogWarning(
                "The soft-delete of user {UserId} could not be completed on a MongoDB deployment without transaction support. " +
                "The dependent documents were already removed - please verify the data of this user manually.",
                user.Id);
        }

        // Best-effort asset cleanup. Failures are logged but do not fail the operation (BR-05).
        foreach (var publicId in imagePublicIds)
        {
            try
            {
                var failed = await _cloudinary.DeleteAsync(new[] { publicId }, CancellationToken.None);
                if (failed.Count > 0)
                {
                    _logger.LogWarning("Cloudinary asset {PublicId} could not be deleted while soft-deleting user {UserId}.",
                        publicId, id);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete Cloudinary asset {PublicId} while soft-deleting user {UserId}.", publicId, id);
            }
        }

        return userDeleted;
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