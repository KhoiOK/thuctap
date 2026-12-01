using System.ComponentModel.DataAnnotations;

namespace UserManagement.Api.Auth;

/// <summary>
/// Configuration of the authentication/authorization layer. Every value is read from
/// the configuration (environment variable, secret store, user-secrets) - NEVER from a
/// committed file. See <c>docs/PHASE-1-SECURITY.md</c> §4.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>The issuer of the access tokens ("user-management-api").</summary>
    [Required]
    public string Issuer { get; set; } = "user-management-api";

    /// <summary>The audience of the access tokens ("user-management-web").</summary>
    [Required]
    public string Audience { get; set; } = "user-management-web";

    /// <summary>
    /// The symmetric key that signs the tokens. It MUST be at least 32 bytes (256 bit)
    /// for HS256. When it is missing or too short the application refuses to start -
    /// a weak signing key would let anybody forge an Admin token.
    /// </summary>
    [Required]
    [MinLength(32, ErrorMessage = "Auth:JwtSigningKey phải dài ít nhất 32 ký tự.")]
    public string JwtSigningKey { get; set; } = string.Empty;

    /// <summary>The lifetime of an access token, in minutes.</summary>
    [Range(5, 24 * 60)]
    public int AccessTokenMinutes { get; set; } = 60;

    /// <summary>
    /// The lifetime of a refresh token, in days. A refresh token is a random opaque
    /// string; only its SHA-256 hash is stored, so a database leak does not hand the
    /// attacker usable tokens.
    /// </summary>
    [Range(1, 365)]
    public int RefreshTokenDays { get; set; } = 7;

    /// <summary>
    /// The account that is created on the first start when the operator collection is
    /// empty. It is only used for the bootstrap; the password must be changed
    /// afterwards.
    /// </summary>
    public string BootstrapAdminUsername { get; set; } = "admin";

    /// <summary>
    /// The password of the bootstrap administrator. When it is empty NO bootstrap
    /// account is created and the application logs a warning - the operator then has
    /// to create the first account through the seed tool.
    /// </summary>
    public string BootstrapAdminPassword { get; set; } = string.Empty;

    /// <summary>The number of failed login attempts before the account is locked.</summary>
    [Range(0, 100)]
    public int MaxFailedLoginAttempts { get; set; } = 10;

    /// <summary>How long an account stays locked, in minutes.</summary>
    [Range(1, 1440)]
    public int LockoutMinutes { get; set; } = 15;
}
