using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Entities;

namespace UserManagement.Api.Data.Mongo.Repositories;

/// <summary>
/// MongoDB implementation of <see cref="IUserRepository"/>.
/// </summary>
public sealed class UserRepository : IUserRepository
{
    private readonly IMongoCollection<UserDocument> _users;

    public UserRepository(IMongoDbContext context)
    {
        _users = context.GetCollection<UserDocument>();
    }

    private static FilterDefinition<UserDocument> ActiveFilter
        => Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, false);

    public async Task<User?> GetByIdAsync(Guid id, bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDocument>.Filter.Eq(u => u.Id, id);
        if (!includeDeleted)
        {
            filter &= ActiveFilter;
        }

        var document = await _users.Find(filter).FirstOrDefaultAsync(cancellationToken);
        return document?.ToEntity();
    }

    public async Task<bool> ExistsByEmailAsync(string email, Guid? excludeUserId = null, CancellationToken cancellationToken = default)
    {
        var filter = ActiveFilter & Builders<UserDocument>.Filter.Eq(u => u.Email, email);
        if (excludeUserId is not null)
        {
            filter &= Builders<UserDocument>.Filter.Ne(u => u.Id, excludeUserId.Value);
        }

        return await _users.Find(filter).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task<bool> ExistsByPhoneNumberAsync(string phoneNumber, Guid? excludeUserId = null, CancellationToken cancellationToken = default)
    {
        var filter = ActiveFilter & Builders<UserDocument>.Filter.Eq(u => u.PhoneNumber, phoneNumber);
        if (excludeUserId is not null)
        {
            filter &= Builders<UserDocument>.Filter.Ne(u => u.Id, excludeUserId.Value);
        }

        return await _users.Find(filter).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task InsertAsync(User user, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var document = user.ToDocument();
        if (session is not null)
        {
            await _users.InsertOneAsync(session, document, cancellationToken: cancellationToken);
            return;
        }

        await _users.InsertOneAsync(document, cancellationToken: cancellationToken);
    }

    public async Task UpdateAsync(User user, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDocument>.Filter.Eq(u => u.Id, user.Id) & ActiveFilter;

        // A targeted $set instead of a full ReplaceOne: the soft-delete flags and the
        // creation timestamp are never touched by an update.
        var update = Builders<UserDocument>.Update
            .Set(u => u.FullName, user.FullName)
            .Set(u => u.FullNameSearch, user.FullNameSearch)
            .Set(u => u.Email, user.Email)
            .Set(u => u.PhoneNumber, user.PhoneNumber)
            .Set(u => u.DateOfBirth, MongoMappings.ToDateOnlyString(user.DateOfBirth))
            .Set(u => u.Gender, user.Gender is null ? null : (int)user.Gender.Value)
            .Set(u => u.Address, user.Address)
            .Set(u => u.UpdatedAt, user.UpdatedAt is null ? null : MongoMappings.ToUtc(user.UpdatedAt.Value));

        var result = session is not null
            ? await _users.UpdateOneAsync(session, filter, update, cancellationToken: cancellationToken)
            : await _users.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);

        if (result.MatchedCount == 0)
        {
            // The user was soft-deleted or removed between the read and the write.
            throw new MongoUserNotFoundException(user.Id);
        }
    }

    public async Task<bool> SoftDeleteAsync(Guid id, DateTime deletedAtUtc, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDocument>.Filter.Eq(u => u.Id, id) & ActiveFilter;

        var update = Builders<UserDocument>.Update
            .Set(u => u.IsDeleted, true)
            .Set(u => u.DeletedAt, MongoMappings.ToUtc(deletedAtUtc))
            .Set(u => u.UpdatedAt, MongoMappings.ToUtc(deletedAtUtc));

        var result = session is not null
            ? await _users.UpdateOneAsync(session, filter, update, cancellationToken: cancellationToken)
            : await _users.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);

        return result.ModifiedCount > 0;
    }

    public async Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedAsync(
        string? keyword,
        string sortBy,
        string sortOrder,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
        => await GetPagedAsync(keyword, sortBy, sortOrder, page, pageSize, ownerUserId: null, cancellationToken);

    /// <summary>
    /// The paged listing with an optional owner restriction. When <paramref name="ownerUserId"/>
    /// is set the result contains ONLY that user's record - the filter is applied in the
    /// database, so the pagination stays correct.
    /// </summary>
    public async Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedAsync(
        string? keyword,
        string sortBy,
        string sortOrder,
        int page,
        int pageSize,
        Guid? ownerUserId,
        CancellationToken cancellationToken = default)
    {
        var filter = ActiveFilter;

        if (ownerUserId is { } owner)
        {
            filter &= Builders<UserDocument>.Filter.Eq(u => u.Id, owner);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            filter &= BuildKeywordFilter(keyword);
        }

        var totalItems = await _users.CountDocumentsAsync(filter, cancellationToken: cancellationToken);

        var sort = BuildSort(sortBy, sortOrder);

        var documents = await _users
            .Find(filter)
            .Sort(sort)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .ToListAsync(cancellationToken);

        var items = documents.Select(d => d.ToEntity()).ToList();
        return (items, totalItems);
    }

    public async Task<long> CountActiveAsync(CancellationToken cancellationToken = default)
        => await _users.CountDocumentsAsync(ActiveFilter, cancellationToken: cancellationToken);

    /// <summary>
    /// Builds the keyword filter. It mirrors the EF Core predicate
    /// <c>FullNameSearch.Contains(norm) || Email.Contains(norm) || PhoneNumber == norm
    /// || PhoneNumber.Contains(norm) || phoneCandidates.Contains(PhoneNumber)
    /// || phoneCandidates.Any(p =&gt; PhoneNumber.Contains(p))</c>.
    ///
    /// The EF Core version used <c>Contains</c> on a case-insensitive SQL collation, so
    /// the MongoDB equivalent is a case-insensitive regular expression. The keyword is
    /// escaped so that a search term containing regex meta-characters is matched
    /// literally (the SQL LIKE did the same).
    /// </summary>
    private static FilterDefinition<UserDocument> BuildKeywordFilter(string keyword)
    {
        // Same normalization as UserService.NormalizeKeyword: lower case + no diacritics.
        // The name column is already stored in that form, and the e-mail / phone
        // columns are ASCII-only so the transformation does not change them.
        var norm = RemoveDiacritics(keyword.ToLowerInvariant());
        var pattern = new BsonRegularExpression(Regex.Escape(norm), "i");

        var phoneCandidates = PhoneSearchCandidates(keyword);

        var or = new List<FilterDefinition<UserDocument>>
        {
            Builders<UserDocument>.Filter.Regex(u => u.FullNameSearch, pattern),
            Builders<UserDocument>.Filter.Regex(u => u.Email, pattern),
            Builders<UserDocument>.Filter.Regex(u => u.PhoneNumber, pattern)
        };

        if (phoneCandidates.Count > 0)
        {
            // Exact match on the local form (e.g. "+84912345678" -> "0912345678").
            or.Add(Builders<UserDocument>.Filter.In(u => u.PhoneNumber, phoneCandidates));
        }

        return Builders<UserDocument>.Filter.Or(or);
    }

    /// <summary>
    /// Builds the phone number variants a keyword may match. Mirrors
    /// <c>UserService.PhoneSearchCandidates</c>: a keyword starting with "+84" (or with
    /// "84" followed by at least 5 digits) also matches the local "0"-prefixed form.
    /// </summary>
    private static List<string> PhoneSearchCandidates(string keyword)
    {
        var cleaned = new string(keyword
            .Where(ch => ch is not (' ' or '.' or '-'))
            .ToArray());

        if (cleaned.Length < 5)
        {
            return new List<string>();
        }

        var local = cleaned switch
        {
            _ when cleaned.StartsWith("+84", StringComparison.Ordinal) => "0" + cleaned[3..],
            _ when cleaned.StartsWith("84", StringComparison.Ordinal) && cleaned.Length >= 5 => "0" + cleaned[2..],
            _ => cleaned
        };

        return local.Length > 0 ? new List<string> { local } : new List<string>();
    }

    /// <summary>
    /// Builds the sort definition. The <c>_id</c> is always the secondary sort key so
    /// the paging is stable and deterministic.
    /// </summary>
    private static SortDefinition<UserDocument> BuildSort(string sortBy, string sortOrder)
    {
        var descending = sortOrder.Equals("desc", StringComparison.OrdinalIgnoreCase);

        return (sortBy.ToLowerInvariant(), descending) switch
        {
            ("fullname", true) => Builders<UserDocument>.Sort.Descending(u => u.FullName).Ascending(u => u.Id),
            ("fullname", false) => Builders<UserDocument>.Sort.Ascending(u => u.FullName).Ascending(u => u.Id),
            ("email", true) => Builders<UserDocument>.Sort.Descending(u => u.Email).Ascending(u => u.Id),
            ("email", false) => Builders<UserDocument>.Sort.Ascending(u => u.Email).Ascending(u => u.Id),
            (_, true) => Builders<UserDocument>.Sort.Descending(u => u.CreatedAt).Ascending(u => u.Id),
            (_, false) => Builders<UserDocument>.Sort.Ascending(u => u.CreatedAt).Ascending(u => u.Id)
        };
    }

    /// <summary>
    /// Removes the Vietnamese diacritics and maps "đ"/"Đ" to "d". Identical to the
    /// helper used by the EF Core version so the search behaves the same way.
    /// </summary>
    private static string RemoveDiacritics(string input)
    {
        var normalized = input.Normalize(NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString()
                 .Replace('đ', 'd')
                 .Replace('Đ', 'd')
                 .Normalize(NormalizationForm.FormC);
    }
}

/// <summary>
/// Thrown when an update targets a user that no longer exists (or was soft-deleted
/// between the read and the write).
/// </summary>
public sealed class MongoUserNotFoundException : Exception
{
    public MongoUserNotFoundException(Guid userId)
        : base($"User {userId} does not exist any more.")
    {
        UserId = userId;
    }

    public Guid UserId { get; }
}