using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo.Documents;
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

    /// <summary>
    /// Undoes a soft-delete: the user becomes visible again and the "deletedAt" stamp is
    /// cleared (Phase 2). It is the counterpart of <see cref="SoftDeleteAsync"/> and is
    /// used by the compensation of a failed soft-delete.
    /// </summary>
    public async Task<bool> RestoreAsync(Guid id, DateTime deletedAtUtc, IClientSessionHandle? session = null, CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDocument>.Filter.Eq(u => u.Id, id);

        var update = Builders<UserDocument>.Update
            .Set(u => u.IsDeleted, false)
            .Set(u => u.DeletedAt, null)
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

        // PHASE 2 - the projection. The list view does NOT need the date of birth, the
        // address, the search name, the soft-delete flag or the timestamps - it needs
        // the id, the name, the e-mail, the phone, the gender and the creation date.
        // Without the projection the driver transfers (and deserializes) every field of
        // every row of the page, including the fields that are then thrown away.
        var projection = Builders<UserDocument>.Projection
            .Include(u => u.Id)
            .Include(u => u.FullName)
            .Include(u => u.Email)
            .Include(u => u.PhoneNumber)
            .Include(u => u.Gender)
            .Include(u => u.CreatedAt);

        var documents = await _users
            .Find(filter)
            .Sort(sort)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .Project<UserDocument>(projection)
            .ToListAsync(cancellationToken);

        var items = documents.Select(d => d.ToEntity()).ToList();
        return (items, totalItems);
    }

    public async Task<long> CountActiveAsync(CancellationToken cancellationToken = default)
        => await _users.CountDocumentsAsync(ActiveFilter, cancellationToken: cancellationToken);

    /// <summary>
    /// Returns a page of the soft-deleted users (Phase 7).
    /// </summary>
    /// <remarks>
    /// The filter is the exact OPPOSITE of <see cref="ActiveFilter"/>: only the
    /// deleted records, and the "deleted at" stamp is part of the projection so the
    /// operator can see WHEN the record was deleted.
    /// </remarks>
    public async Task<(IReadOnlyList<User> Items, long TotalItems)> GetPagedDeletedAsync(
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<UserDocument>.Filter.Eq(u => u.IsDeleted, true);

        var totalItems = await _users.CountDocumentsAsync(filter, cancellationToken: cancellationToken);

        var projection = Builders<UserDocument>.Projection
            .Include(u => u.Id)
            .Include(u => u.FullName)
            .Include(u => u.Email)
            .Include(u => u.PhoneNumber)
            .Include(u => u.CreatedAt)
            .Include(u => u.DeletedAt);

        var documents = await _users
            .Find(filter)
            .SortByDescending(u => u.DeletedAt)
            .Skip((page - 1) * pageSize)
            .Limit(pageSize)
            .Project<UserDocument>(projection)
            .ToListAsync(cancellationToken);

        var items = documents.Select(d => d.ToEntity()).ToList();
        return (items, totalItems);
    }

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
    ///
    /// <para>
    /// <b>PHASE 2 - tokenization.</b> The old implementation matched the WHOLE keyword
    /// as one substring, so "Nguyễn Văn" did not find "Nguyễn Văn A" (the substring
    /// "nguyen van" is in "nguyen van a", so it did match) but "Văn Nguyễn" did not find
    /// "Nguyễn Văn" at all - the words were in the wrong order. The keyword is now
    /// split into tokens and EVERY token must match somewhere in the record, in any
    /// order and possibly in a different field ("Van" can come from the name and
    /// "0912" from the phone number). That is what a user expects from a search box.
    /// </para>
    /// </summary>
    private static FilterDefinition<UserDocument> BuildKeywordFilter(string keyword)
    {
        // Same normalization as UserService.NormalizeKeyword: lower case + no diacritics.
        // The name column is already stored in that form, and the e-mail / phone
        // columns are ASCII-only so the transformation does not change them.
        var norm = RemoveDiacritics(keyword.ToLowerInvariant());

        var phoneCandidates = PhoneSearchCandidates(keyword);

        // A single token keeps the exact behaviour of the old implementation: the
        // whole token must appear somewhere in the record.
        var tokens = Tokenize(norm);

        if (tokens.Count == 0)
        {
            // The keyword consists only of separators - it matches everything.
            return Builders<UserDocument>.Filter.Empty;
        }

        var and = new List<FilterDefinition<UserDocument>>();

        foreach (var token in tokens)
        {
            var pattern = new BsonRegularExpression(Regex.Escape(token), "i");

            var or = new List<FilterDefinition<UserDocument>>
            {
                Builders<UserDocument>.Filter.Regex(u => u.FullNameSearch, pattern),
                Builders<UserDocument>.Filter.Regex(u => u.Email, pattern),
                Builders<UserDocument>.Filter.Regex(u => u.PhoneNumber, pattern)
            };

            // The exact match on the local phone form is added to EVERY token, because
            // the token may be the phone number in its international form.
            if (phoneCandidates.Count > 0)
            {
                or.Add(Builders<UserDocument>.Filter.In(u => u.PhoneNumber, phoneCandidates));
            }

            and.Add(Builders<UserDocument>.Filter.Or(or));
        }

        return Builders<UserDocument>.Filter.And(and);
    }

    /// <summary>
    /// Splits a normalized keyword into the tokens that must ALL match. The
    /// separators are the whitespace and the punctuation that is common in a search
    /// box. A token that is shorter than two characters is dropped - a single
    /// character would match almost everything and would only slow the query down.
    /// </summary>
    private static List<string> Tokenize(string normalizedKeyword)
    {
        if (string.IsNullOrWhiteSpace(normalizedKeyword))
        {
            return new List<string>();
        }

        var separators = new[] { ' ', '\t', '\r', '\n', ',', ';', '.', '-', '_', '/', '\\', '@', '+', '(', ')', '[', ']' };

        return normalizedKeyword
            .Split(separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();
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