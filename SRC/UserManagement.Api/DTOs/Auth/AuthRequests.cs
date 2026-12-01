using System.ComponentModel.DataAnnotations;

namespace UserManagement.Api.DTOs.Auth;

/// <summary>API-14: the credentials of a login.</summary>
public sealed class LoginRequest
{
    [Required(ErrorMessage = "Tên đăng nhập là bắt buộc.")]
    [StringLength(64, MinimumLength = 3)]
    public string Username { get; set; } = string.Empty;

    [Required(ErrorMessage = "Mật khẩu là bắt buộc.")]
    [StringLength(128)]
    public string Password { get; set; } = string.Empty;
}

/// <summary>API-15: the refresh of an access token.</summary>
public sealed class RefreshRequest
{
    [Required(ErrorMessage = "Refresh token là bắt buộc.")]
    public string RefreshToken { get; set; } = string.Empty;
}

/// <summary>API-16: the logout (the refresh token is revoked).</summary>
public sealed class LogoutRequest
{
    [Required(ErrorMessage = "Refresh token là bắt buộc.")]
    public string RefreshToken { get; set; } = string.Empty;
}

/// <summary>The answer of a successful login / refresh.</summary>
public sealed class AuthTokenResponse
{
    public string AccessToken { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;

    public string TokenType { get; set; } = "Bearer";

    public int ExpiresInSeconds { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public Guid AccountId { get; set; }

    public string Username { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    /// <summary>
    /// The id of the person the account owns. It is <c>null</c> for an account that is
    /// not linked to a user record (a service account).
    /// </summary>
    public Guid? UserId { get; set; }
}

/// <summary>API-17: the current identity of the caller.</summary>
public sealed class CurrentUserResponse
{
    public Guid AccountId { get; set; }

    public string Username { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public Guid? UserId { get; set; }

    public bool IsAdmin { get; set; }
}

/// <summary>API-18: create a login account (admin only).</summary>
public sealed class CreateAccountRequest
{
    [Required(ErrorMessage = "Tên đăng nhập là bắt buộc.")]
    [StringLength(64, MinimumLength = 3)]
    public string Username { get; set; } = string.Empty;

    [Required(ErrorMessage = "Mật khẩu là bắt buộc.")]
    [StringLength(128)]
    public string Password { get; set; } = string.Empty;

    /// <summary>"Admin" or "User".</summary>
    [Required(ErrorMessage = "Vai trò là bắt buộc.")]
    public string Role { get; set; } = "User";

    /// <summary>The person the account belongs to. Optional for a service account.</summary>
    public Guid? UserId { get; set; }
}

/// <summary>API-18b: update a login account (admin only).</summary>
public sealed class UpdateAccountRequest
{
    /// <summary>"Admin" or "User". <c>null</c> keeps the current role.</summary>
    public string? Role { get; set; }

    /// <summary>Enable or disable the account. <c>null</c> keeps the current state.</summary>
    public bool? IsActive { get; set; }

    /// <summary>A new password. <c>null</c> keeps the current one.</summary>
    [StringLength(128)]
    public string? NewPassword { get; set; }
}

/// <summary>The safe projection of a login account (never the password hash).</summary>
public sealed class AccountSummaryDto
{
    public Guid Id { get; set; }

    public string Username { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public Guid? UserId { get; set; }

    public bool IsActive { get; set; }

    public bool IsLockedOut { get; set; }

    public int FailedLoginAttempts { get; set; }

    public DateTime CreatedAt { get; set; }
}
