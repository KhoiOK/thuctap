using System.ComponentModel.DataAnnotations;

namespace UserManagement.Web.ViewModels.Auth;

/// <summary>
/// The login form of the web application.
/// </summary>
public sealed class LoginViewModel
{
    [Required(ErrorMessage = "Vui lòng nhập tên đăng nhập.")]
    [StringLength(64, MinimumLength = 3, ErrorMessage = "Tên đăng nhập phải dài từ 3 đến 64 ký tự.")]
    [Display(Name = "Tên đăng nhập")]
    public string Username { get; set; } = string.Empty;

    [Required(ErrorMessage = "Vui lòng nhập mật khẩu.")]
    [StringLength(128)]
    [DataType(DataType.Password)]
    [Display(Name = "Mật khẩu")]
    public string Password { get; set; } = string.Empty;

    /// <summary>The page to return to after a successful login.</summary>
    public string? ReturnUrl { get; set; }

    /// <summary>A general error message (wrong credentials, locked account, ...).</summary>
    public string? ErrorMessage { get; set; }
}
