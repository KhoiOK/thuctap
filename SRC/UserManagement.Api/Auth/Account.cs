using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace UserManagement.Api.Auth;

/// <summary>
/// A login account. It is deliberately SEPARATE from the <c>users</c> collection:
/// a login account is a credential, a user record is the managed person. A person
/// without a login account still exists in the system (it was created by an admin),
/// and an account can be locked without touching the person it belongs to.
/// </summary>
public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The login name (case-insensitive, unique).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>The normalized (lower case) username - the value the unique index uses.</summary>
    public string UsernameNormalized { get; set; } = string.Empty;

    /// <summary>The hashed password. Never the plain password.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>The role: <see cref="AppRoles.Admin"/> or <see cref="AppRoles.User"/>.</summary>
    public string Role { get; set; } = AppRoles.User;

    /// <summary>
    /// The id of the <c>users</c> record this account belongs to. It may be empty for an
    /// account that has not been linked to a person yet (e.g. a service account).
    /// </summary>
    public Guid? UserId { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>The number of consecutive failed login attempts.</summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>When the account was locked (null = not locked).</summary>
    public DateTime? LockedOutUntil { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? UpdatedAt { get; set; }

    public bool IsLockedOut(DateTime nowUtc) => LockedOutUntil is { } until && until > nowUtc;
}

/// <summary>
/// Password hashing. ASP.NET Core Identity's <see cref="PasswordHasher{TUser}"/> is
/// used instead of a hand-rolled hash: it is PBKDF2 with a per-password salt and a
/// versioned format, so the parameters can be raised later without invalidating the
/// existing hashes.
/// </summary>
public sealed class PasswordService
{
    private readonly PasswordHasher<Account> _hasher = new();

    public string Hash(string password)
        => _hasher.HashPassword(new Account(), password);

    public bool Verify(string password, string passwordHash)
    {
        if (string.IsNullOrEmpty(passwordHash))
        {
            return false;
        }

        try
        {
            var result = _hasher.VerifyHashedPassword(new Account(), passwordHash, password);
            return result != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            // A corrupt hash in the database must not throw a 500 - it is a failed login.
            return false;
        }
    }

    /// <summary>
    /// True when the hash was created with an outdated parameter set and should be
    /// re-hashed on the next successful login.
    /// </summary>
    public bool NeedsRehash(string passwordHash)
    {
        try
        {
            return _hasher.VerifyHashedPassword(new Account(), "placeholder", passwordHash)
                == PasswordVerificationResult.SuccessRehashNeeded;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Normalization helpers for the login name and the password policy.
/// </summary>
public static class AccountRules
{
    /// <summary>The minimum length of a password.</summary>
    public const int MinPasswordLength = 8;

    /// <summary>
    /// Normalizes the username: trimmed and lower-cased. The unique index is built on
    /// the normalized value, so "Admin" and "admin" are the same account.
    /// </summary>
    public static string NormalizeUsername(string username)
        => (username ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>
    /// Validates the password policy. Returns the list of problems; an empty list means
    /// the password is acceptable.
    /// </summary>
    public static IReadOnlyList<string> ValidatePassword(string? password)
    {
        var errors = new List<string>();

        if (string.IsNullOrEmpty(password))
        {
            errors.Add("Mật khẩu là bắt buộc.");
            return errors;
        }

        if (password.Length < MinPasswordLength)
        {
            errors.Add($"Mật khẩu phải có ít nhất {MinPasswordLength} ký tự.");
        }

        if (password.Length > 128)
        {
            errors.Add("Mật khẩu không được dài quá 128 ký tự.");
        }

        var hasLetter = false;
        var hasDigit = false;
        foreach (var character in password)
        {
            if (char.IsLetter(character)) hasLetter = true;
            if (char.IsDigit(character)) hasDigit = true;
        }

        if (!hasLetter) errors.Add("Mật khẩu phải có ít nhất một chữ cái.");
        if (!hasDigit) errors.Add("Mật khẩu phải có ít nhất một chữ số.");

        return errors;
    }

    /// <summary>
    /// Hashes a refresh token with SHA-256. The token itself is a random 256-bit value
    /// that is only known to the client; only the hash is stored, so a leaked database
    /// does not hand out usable refresh tokens.
    /// </summary>
    public static string HashToken(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes);
    }

    /// <summary>Creates a cryptographically random refresh token (base64url, 32 bytes).</summary>
    public static string CreateRefreshToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}
