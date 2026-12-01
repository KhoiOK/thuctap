using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;

namespace UserManagement.Api.Auth;

/// <summary>
/// The MongoDB representation of an <see cref="Account"/>.
/// </summary>
public sealed class AccountDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    public string Username { get; set; } = string.Empty;

    public string UsernameNormalized { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;

    public string Role { get; set; } = AppRoles.User;

    [BsonRepresentation(BsonType.String)]
    public Guid? UserId { get; set; }

    public bool IsActive { get; set; } = true;

    public int FailedLoginAttempts { get; set; }

    [BsonRepresentation(BsonType.String)]
    public DateTime? LockedOutUntil { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// A stored refresh token. Only the SHA-256 hash of the token is kept.
/// </summary>
public sealed class RefreshTokenDocument
{
    [BsonId]
    [BsonRepresentation(BsonType.String)]
    public Guid Id { get; set; }

    /// <summary>The SHA-256 hash of the opaque token.</summary>
    public string TokenHash { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.String)]
    public Guid AccountId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAt { get; set; }

    /// <summary>When the token was revoked (null = still valid).</summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>
    /// The id of the token that replaced this one. A refresh rotates the token; the old
    /// one is revoked and linked, so a replay of a stolen token is detectable.
    /// </summary>
    [BsonRepresentation(BsonType.String)]
    public Guid? ReplacedByTokenId { get; set; }
}

/// <summary>
/// Storage of the login accounts and the refresh tokens.
/// </summary>
public interface IAccountRepository
{
    Task<Account?> GetByUsernameAsync(string normalizedUsername, CancellationToken cancellationToken = default);

    Task<Account?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> ExistsByUsernameAsync(string normalizedUsername, CancellationToken cancellationToken = default);

    /// <summary>Returns every account (the collection only holds operators).</summary>
    Task<IReadOnlyList<Account>> ListAllAsync(CancellationToken cancellationToken = default);

    Task InsertAsync(Account account, CancellationToken cancellationToken = default);

    Task UpdateAsync(Account account, CancellationToken cancellationToken = default);

    /// <summary>Removes an account permanently.</summary>
    Task DeleteAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task<int> CountAsync(CancellationToken cancellationToken = default);

    // ---- refresh tokens ----

    Task InsertRefreshTokenAsync(RefreshTokenDocument token, CancellationToken cancellationToken = default);

    Task<RefreshTokenDocument?> GetRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default);

    Task RevokeRefreshTokenAsync(Guid tokenId, Guid? replacedBy, DateTime nowUtc, CancellationToken cancellationToken = default);

    Task RevokeAllRefreshTokensAsync(Guid accountId, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Removes the refresh tokens that expired before the given moment.</summary>
    Task<int> PurgeExpiredRefreshTokensAsync(DateTime beforeUtc, CancellationToken cancellationToken = default);
}

/// <summary>
/// MongoDB implementation of <see cref="IAccountRepository"/>.
/// </summary>
public sealed class AccountRepository : IAccountRepository
{
    private readonly IMongoCollection<AccountDocument> _accounts;
    private readonly IMongoCollection<RefreshTokenDocument> _tokens;

    public AccountRepository(IMongoDbContext context)
    {
        _accounts = context.GetCollection<AccountDocument>();
        _tokens = context.GetCollection<RefreshTokenDocument>();
    }

    public async Task<Account?> GetByUsernameAsync(string normalizedUsername, CancellationToken cancellationToken = default)
    {
        var document = await _accounts
            .Find(Builders<AccountDocument>.Filter.Eq(a => a.UsernameNormalized, normalizedUsername))
            .FirstOrDefaultAsync(cancellationToken);
        return document?.ToEntity();
    }

    public async Task<Account?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var document = await _accounts
            .Find(Builders<AccountDocument>.Filter.Eq(a => a.Id, id))
            .FirstOrDefaultAsync(cancellationToken);
        return document?.ToEntity();
    }

    public async Task<bool> ExistsByUsernameAsync(string normalizedUsername, CancellationToken cancellationToken = default)
    {
        var filter = Builders<AccountDocument>.Filter.Eq(a => a.UsernameNormalized, normalizedUsername);
        return await _accounts.Find(filter).Limit(1).AnyAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Account>> ListAllAsync(CancellationToken cancellationToken = default)
    {
        var documents = await _accounts
            .Find(FilterDefinition<AccountDocument>.Empty)
            .SortBy(a => a.UsernameNormalized)
            .ToListAsync(cancellationToken);
        return documents.Select(d => d.ToEntity()).ToList();
    }

    public async Task InsertAsync(Account account, CancellationToken cancellationToken = default)
        => await _accounts.InsertOneAsync(account.ToDocument(), cancellationToken: cancellationToken);

    public async Task UpdateAsync(Account account, CancellationToken cancellationToken = default)
    {
        var filter = Builders<AccountDocument>.Filter.Eq(a => a.Id, account.Id);
        var update = Builders<AccountDocument>.Update
            .Set(a => a.Username, account.Username)
            .Set(a => a.UsernameNormalized, account.UsernameNormalized)
            .Set(a => a.PasswordHash, account.PasswordHash)
            .Set(a => a.Role, account.Role)
            .Set(a => a.UserId, account.UserId)
            .Set(a => a.IsActive, account.IsActive)
            .Set(a => a.FailedLoginAttempts, account.FailedLoginAttempts)
            .Set(a => a.LockedOutUntil, account.LockedOutUntil)
            .Set(a => a.UpdatedAt, account.UpdatedAt);

        await _accounts.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
        => (int)await _accounts.CountDocumentsAsync(FilterDefinition<AccountDocument>.Empty, cancellationToken: cancellationToken);

    public async Task DeleteAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var filter = Builders<AccountDocument>.Filter.Eq(a => a.Id, accountId);
        await _accounts.DeleteOneAsync(filter, cancellationToken);
    }

    public async Task InsertRefreshTokenAsync(RefreshTokenDocument token, CancellationToken cancellationToken = default)
        => await _tokens.InsertOneAsync(token, cancellationToken: cancellationToken);

    public async Task<RefreshTokenDocument?> GetRefreshTokenAsync(string tokenHash, CancellationToken cancellationToken = default)
        => await _tokens
            .Find(Builders<RefreshTokenDocument>.Filter.Eq(t => t.TokenHash, tokenHash))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task RevokeRefreshTokenAsync(Guid tokenId, Guid? replacedBy, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<RefreshTokenDocument>.Filter.Eq(t => t.Id, tokenId);
        var update = Builders<RefreshTokenDocument>.Update
            .Set(t => t.RevokedAt, nowUtc)
            .Set(t => t.ReplacedByTokenId, replacedBy);
        await _tokens.UpdateOneAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task RevokeAllRefreshTokensAsync(Guid accountId, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<RefreshTokenDocument>.Filter.Eq(t => t.AccountId, accountId)
            & Builders<RefreshTokenDocument>.Filter.Eq(t => t.RevokedAt, null);
        var update = Builders<RefreshTokenDocument>.Update.Set(t => t.RevokedAt, nowUtc);
        await _tokens.UpdateManyAsync(filter, update, cancellationToken: cancellationToken);
    }

    public async Task<int> PurgeExpiredRefreshTokensAsync(DateTime beforeUtc, CancellationToken cancellationToken = default)
    {
        var filter = Builders<RefreshTokenDocument>.Filter.Lt(t => t.ExpiresAt, beforeUtc);
        var result = await _tokens.DeleteManyAsync(filter, cancellationToken);
        return (int)result.DeletedCount;
    }
}

internal static class AccountMapping
{
    public static AccountDocument ToDocument(this Account account) => new()
    {
        Id = account.Id,
        Username = account.Username,
        UsernameNormalized = account.UsernameNormalized,
        PasswordHash = account.PasswordHash,
        Role = account.Role,
        UserId = account.UserId,
        IsActive = account.IsActive,
        FailedLoginAttempts = account.FailedLoginAttempts,
        LockedOutUntil = account.LockedOutUntil,
        CreatedAt = account.CreatedAt,
        UpdatedAt = account.UpdatedAt
    };

    public static Account ToEntity(this AccountDocument document) => new()
    {
        Id = document.Id,
        Username = document.Username,
        UsernameNormalized = document.UsernameNormalized,
        PasswordHash = document.PasswordHash,
        Role = document.Role,
        UserId = document.UserId,
        IsActive = document.IsActive,
        FailedLoginAttempts = document.FailedLoginAttempts,
        LockedOutUntil = document.LockedOutUntil,
        CreatedAt = document.CreatedAt,
        UpdatedAt = document.UpdatedAt
    };
}
