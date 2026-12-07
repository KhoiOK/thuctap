using System.Security.Claims;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace UserManagement.Api.Auth;

/// <summary>
/// The outcome of a login attempt. A failure is described by a code (never by a
/// message that reveals whether the username or the password was wrong).
/// </summary>
public enum LoginFailureReason
{
    None = 0,
    InvalidCredentials,
    AccountDisabled,
    AccountLocked
}

public sealed record LoginResult(
    bool Succeeded,
    LoginFailureReason Reason,
    AuthTokenResult? Tokens,
    int RemainingAttempts);

/// <summary>
/// The login / token / account management operations.
/// </summary>
public interface IAuthService
{
    Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default);

    Task<AuthTokenResult?> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountSummary>> ListAccountsAsync(CancellationToken cancellationToken = default);

    Task<AccountSummary?> CreateAccountAsync(
        string username, string password, string role, Guid? userId,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateAccountAsync(
        Guid accountId, string? role, bool? isActive, string? newPassword,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAccountAsync(Guid accountId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the bootstrap administrator when the account collection is empty. It is
    /// idempotent: it does nothing when an account already exists.
    /// </summary>
    Task<bool> EnsureBootstrapAdminAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A safe projection of an account - it never carries the password hash.
/// </summary>
public sealed record AccountSummary(
    Guid Id,
    string Username,
    string Role,
    Guid? UserId,
    bool IsActive,
    bool IsLockedOut,
    int FailedLoginAttempts,
    DateTime CreatedAt);

/// <summary>
/// Default <see cref="IAuthService"/> implementation.
/// </summary>
public sealed class AuthService : IAuthService
{
    private readonly IAccountRepository _accounts;
    private readonly IPasswordService _passwords;
    private readonly ITokenService _tokens;
    private readonly AuthOptions _options;
    private readonly ILogger<AuthService> _logger;
    private readonly TimeProvider _time;

    public AuthService(
        IAccountRepository accounts,
        IPasswordService passwords,
        ITokenService tokens,
        IOptions<AuthOptions> options,
        ILogger<AuthService> logger,
        TimeProvider time)
    {
        _accounts = accounts;
        _passwords = passwords;
        _tokens = tokens;
        _options = options.Value;
        _logger = logger;
        _time = time;
    }

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var normalized = AccountRules.NormalizeUsername(username);
        var account = await _accounts.GetByUsernameAsync(normalized, cancellationToken);

        // The same answer for "unknown user" and "wrong password" - otherwise the
        // endpoint becomes a user enumeration oracle.
        var genericFailure = new LoginResult(false, LoginFailureReason.InvalidCredentials, null, 0);

        if (account is null)
        {
            // Spend a comparable amount of time so the response time does not reveal
            // whether the username exists.
            _ = _passwords.Verify(password ?? string.Empty, "AQAAAAIAAYagAAAAEK1u");
            return genericFailure;
        }

        var now = _time.GetUtcNow().UtcDateTime;

        if (account.IsLockedOut(now))
        {
            return new LoginResult(false, LoginFailureReason.AccountLocked, null, 0);
        }

        if (!account.IsActive)
        {
            return new LoginResult(false, LoginFailureReason.AccountDisabled, null, 0);
        }

        if (!_passwords.Verify(password ?? string.Empty, account.PasswordHash))
        {
            await RegisterFailedAttemptAsync(account, now, cancellationToken);
            var remaining = Math.Max(0, _options.MaxFailedLoginAttempts - account.FailedLoginAttempts - 1);
            return new LoginResult(false, LoginFailureReason.InvalidCredentials, null, remaining);
        }

        // A successful login resets the counter and the lock.
        if (account.FailedLoginAttempts > 0 || account.LockedOutUntil is not null)
        {
            account.FailedLoginAttempts = 0;
            account.LockedOutUntil = null;
            account.UpdatedAt = now;
            await _accounts.UpdateAsync(account, cancellationToken);
        }

        var tokens = await IssueAsync(account, now, cancellationToken);
        return new LoginResult(true, LoginFailureReason.None, tokens, 0);
    }

    private async Task RegisterFailedAttemptAsync(Account account, DateTime now, CancellationToken cancellationToken)
    {
        account.FailedLoginAttempts += 1;
        account.UpdatedAt = now;

        if (_options.MaxFailedLoginAttempts > 0 && account.FailedLoginAttempts >= _options.MaxFailedLoginAttempts)
        {
            account.LockedOutUntil = now.AddMinutes(_options.LockoutMinutes);
            _logger.LogWarning(
                "The account {Username} was locked after {Attempts} failed login attempts.",
                account.Username, account.FailedLoginAttempts);
        }

        await _accounts.UpdateAsync(account, cancellationToken);
    }

    public async Task<AuthTokenResult?> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var hash = AccountRules.HashToken(refreshToken);
        var stored = await _accounts.GetRefreshTokenAsync(hash, cancellationToken);

        if (stored is null)
        {
            return null;
        }

        if (stored.RevokedAt is not null)
        {
            // A revoked token was replayed. That means the token leaked, so EVERY token
            // of the account is revoked - the attacker and the legitimate user are
            // logged out and the operator is warned.
            _logger.LogWarning(
                "A revoked refresh token was replayed for account {AccountId}. All tokens of the account were revoked.",
                stored.AccountId);
            await _accounts.RevokeAllRefreshTokensAsync(stored.AccountId, now, cancellationToken);
            return null;
        }

        if (stored.ExpiresAt <= now)
        {
            return null;
        }

        var account = await _accounts.GetByIdAsync(stored.AccountId, cancellationToken);
        if (account is null || !account.IsActive)
        {
            return null;
        }

        // Rotate the token: the presented one is revoked and a new one is issued.
        var next = await IssueAsync(account, now, cancellationToken);
        await _accounts.RevokeRefreshTokenAsync(stored.Id, null, now, cancellationToken);
        return next;
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            return;
        }

        var hash = AccountRules.HashToken(refreshToken);
        var stored = await _accounts.GetRefreshTokenAsync(hash, cancellationToken);
        if (stored is null || stored.RevokedAt is not null)
        {
            return;
        }

        await _accounts.RevokeRefreshTokenAsync(stored.Id, null, _time.GetUtcNow().UtcDateTime, cancellationToken);
    }

    private async Task<AuthTokenResult> IssueAsync(Account account, DateTime now, CancellationToken cancellationToken)
    {
        var refreshToken = AccountRules.CreateRefreshToken();
        var refreshExpires = now.AddDays(_options.RefreshTokenDays);

        await _accounts.InsertRefreshTokenAsync(new RefreshTokenDocument
        {
            Id = Guid.NewGuid(),
            TokenHash = AccountRules.HashToken(refreshToken),
            AccountId = account.Id,
            CreatedAt = now,
            ExpiresAt = refreshExpires
        }, cancellationToken);

        return _tokens.IssueTokens(account, refreshToken, refreshExpires);
    }
    public async Task<IReadOnlyList<AccountSummary>> ListAccountsAsync(CancellationToken cancellationToken = default)
    {
        // The repository only offers lookups by id / username, so the listing goes
        // through a dedicated query below. It is kept small on purpose: the account
        // collection holds operators, not business data.
        var all = await _accounts.ListAllAsync(cancellationToken);
        var now = _time.GetUtcNow().UtcDateTime;
        return all.Select(a => ToSummary(a, now)).ToList();
    }

    public async Task<AccountSummary?> CreateAccountAsync(
        string username, string password, string role, Guid? userId,
        CancellationToken cancellationToken = default)
    {
        var trimmed = (username ?? string.Empty).Trim();
        if (trimmed.Length < 3 || trimmed.Length > 64)
        {
            throw new ArgumentException("Tên đăng nhập phải dài từ 3 đến 64 ký tự.", nameof(username));
        }

        var passwordErrors = AccountRules.ValidatePassword(password);
        if (passwordErrors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", passwordErrors), nameof(password));
        }

        var normalizedRole = NormalizeRole(role);
        var normalized = AccountRules.NormalizeUsername(trimmed);

        if (await _accounts.ExistsByUsernameAsync(normalized, cancellationToken))
        {
            throw new InvalidOperationException("Tên đăng nhập đã tồn tại.");
        }

        var account = new Account
        {
            Id = Guid.NewGuid(),
            Username = trimmed,
            UsernameNormalized = normalized,
            PasswordHash = _passwords.Hash(password),
            Role = normalizedRole,
            UserId = userId,
            IsActive = true,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        await _accounts.InsertAsync(account, cancellationToken);
        return ToSummary(account, _time.GetUtcNow().UtcDateTime);
    }

    public async Task<bool> UpdateAccountAsync(
        Guid accountId, string? role, bool? isActive, string? newPassword,
        CancellationToken cancellationToken = default)
    {
        var account = await _accounts.GetByIdAsync(accountId, cancellationToken);
        if (account is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(role))
        {
            account.Role = NormalizeRole(role);
        }

        if (isActive is { } active)
        {
            account.IsActive = active;
            if (!active)
            {
                // A disabled account must not keep a usable session.
                await _accounts.RevokeAllRefreshTokensAsync(account.Id, _time.GetUtcNow().UtcDateTime, cancellationToken);
            }
        }

        if (!string.IsNullOrEmpty(newPassword))
        {
            var passwordErrors = AccountRules.ValidatePassword(newPassword);
            if (passwordErrors.Count > 0)
            {
                throw new ArgumentException(string.Join(" ", passwordErrors), nameof(newPassword));
            }
            account.PasswordHash = _passwords.Hash(newPassword);
            account.FailedLoginAttempts = 0;
            account.LockedOutUntil = null;
            await _accounts.RevokeAllRefreshTokensAsync(account.Id, _time.GetUtcNow().UtcDateTime, cancellationToken);
        }

        account.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        await _accounts.UpdateAsync(account, cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var account = await _accounts.GetByIdAsync(accountId, cancellationToken);
        if (account is null)
        {
            return false;
        }

        await _accounts.RevokeAllRefreshTokensAsync(accountId, _time.GetUtcNow().UtcDateTime, cancellationToken);
        await _accounts.DeleteAsync(accountId, cancellationToken);
        return true;
    }

    public async Task<bool> EnsureBootstrapAdminAsync(CancellationToken cancellationToken = default)
    {
        if (await _accounts.CountAsync(cancellationToken) > 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_options.BootstrapAdminPassword))
        {
            _logger.LogWarning(
                "There is no login account yet and Auth:BootstrapAdminPassword is not set. " +
                "No account was created. Set the password (or run the seed tool) to create the first administrator.");
            return false;
        }

        var passwordErrors = AccountRules.ValidatePassword(_options.BootstrapAdminPassword);
        if (passwordErrors.Count > 0)
        {
            _logger.LogError(
                "The bootstrap administrator was NOT created because the configured password does not meet the policy: {Errors}",
                string.Join(" ", passwordErrors));
            return false;
        }

        var account = new Account
        {
            Id = Guid.NewGuid(),
            Username = _options.BootstrapAdminUsername,
            UsernameNormalized = AccountRules.NormalizeUsername(_options.BootstrapAdminUsername),
            PasswordHash = _passwords.Hash(_options.BootstrapAdminPassword),
            Role = AppRoles.Admin,
            IsActive = true,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        await _accounts.InsertAsync(account, cancellationToken);
        _logger.LogWarning(
            "The bootstrap administrator '{Username}' was created. Change the password immediately.",
            account.Username);
        return true;
    }

    private static string NormalizeRole(string role)
    {
        var value = (role ?? string.Empty).Trim();
        if (string.Equals(value, AppRoles.Admin, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.Admin;
        }
        if (string.Equals(value, AppRoles.User, StringComparison.OrdinalIgnoreCase))
        {
            return AppRoles.User;
        }
        throw new ArgumentException("Vai trò không hợp lệ. Chỉ chấp nhận 'Admin' hoặc 'User'.", nameof(role));
    }

    private static AccountSummary ToSummary(Account account, DateTime nowUtc) => new(
        account.Id,
        account.Username,
        account.Role,
        account.UserId,
        account.IsActive,
        account.IsLockedOut(nowUtc),
        account.FailedLoginAttempts,
        account.CreatedAt);
}

/// <summary>
/// The password hasher used by <see cref="AuthService"/>.
/// </summary>
public interface IPasswordService
{
    string Hash(string password);

    bool Verify(string password, string passwordHash);
}

/// <summary>
/// The default <see cref="IPasswordService"/> - ASP.NET Core Identity's PBKDF2 hasher.
/// </summary>
public sealed class PasswordServiceAdapter : IPasswordService
{
    private readonly PasswordService _inner = new();

    public string Hash(string password) => _inner.Hash(password);

    public bool Verify(string password, string passwordHash) => _inner.Verify(password, passwordHash);
}
