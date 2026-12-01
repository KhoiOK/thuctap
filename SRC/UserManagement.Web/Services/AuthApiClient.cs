using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UserManagement.Web.Services;

/// <summary>
/// The DTOs of the authentication endpoints of the API (API-14 to API-18).
/// </summary>
public sealed record AuthTokenDto
{
    [JsonPropertyName("accessToken")]
    public string AccessToken { get; init; } = string.Empty;

    [JsonPropertyName("refreshToken")]
    public string RefreshToken { get; init; } = string.Empty;

    [JsonPropertyName("tokenType")]
    public string TokenType { get; init; } = "Bearer";

    [JsonPropertyName("expiresInSeconds")]
    public int ExpiresInSeconds { get; init; }

    [JsonPropertyName("expiresAtUtc")]
    public DateTime ExpiresAtUtc { get; init; }

    [JsonPropertyName("accountId")]
    public Guid AccountId { get; init; }

    [JsonPropertyName("username")]
    public string Username { get; init; } = string.Empty;

    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("userId")]
    public Guid? UserId { get; init; }
}

public sealed record CurrentUserDto
{
    [JsonPropertyName("accountId")]
    public Guid AccountId { get; init; }

    [JsonPropertyName("username")]
    public string Username { get; init; } = string.Empty;

    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("userId")]
    public Guid? UserId { get; init; }

    [JsonPropertyName("isAdmin")]
    public bool IsAdmin { get; init; }
}

/// <summary>
/// The client of the authentication endpoints. It is deliberately separate from
/// <see cref="IUsersApiClient"/>: the auth calls are the only ones that do NOT carry
/// a bearer token.
/// </summary>
public interface IAuthApiClient
{
    Task<AuthTokenDto?> LoginAsync(string username, string password, CancellationToken cancellationToken = default);

    Task<AuthTokenDto?> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task<CurrentUserDto?> GetCurrentUserAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The default <see cref="IAuthApiClient"/>. It reads the bearer token from the
/// <see cref="IHttpContextAccessor"/> so the normal calls are authenticated without
/// every caller having to pass the token around.
/// </summary>
public sealed class AuthApiClient : IAuthApiClient
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IApiClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<AuthApiClient> _logger;

    public AuthApiClient(
        IApiClient client,
        IHttpContextAccessor httpContextAccessor,
        ILogger<AuthApiClient> logger)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public async Task<AuthTokenDto?> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post, "api/v1/auth/login",
            new { username, password }, bearerToken: null, cancellationToken);

        return await ReadAsync<AuthTokenDto>(response, cancellationToken);
    }

    public async Task<AuthTokenDto?> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post, "api/v1/auth/refresh",
            new { refreshToken }, bearerToken: null, cancellationToken);

        return await ReadAsync<AuthTokenDto>(response, cancellationToken);
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Post, "api/v1/auth/logout",
                new { refreshToken }, bearerToken: null, cancellationToken);
        }
        catch (ApiTransportException ex)
        {
            // The logout is best-effort: the cookie is deleted locally in any case.
            _logger.LogWarning(ex, "Could not reach the API to revoke the refresh token.");
        }
    }

    public async Task<CurrentUserDto?> GetCurrentUserAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, "api/v1/auth/me", body: null,
            bearerToken: CurrentBearerToken(), cancellationToken);

        return await ReadAsync<CurrentUserDto>(response, cancellationToken);
    }

    /// <summary>
    /// The bearer token of the current request. It is read from the cookie that the
    /// login action stored, so the whole application is authenticated without the
    /// token being threaded through every call.
    /// </summary>
    internal string? CurrentBearerToken()
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return null;
        }

        return context.Request.Cookies[AuthCookieNames.AccessToken];
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, object? body, string? bearerToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url);

            if (body is not null)
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body, JsonOpts),
                    System.Text.Encoding.UTF8,
                    "application/json");
            }

            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }

            return await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during {Method} {Url}", method, url);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }
    }

    private async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOpts, cancellationToken);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse the authentication response.");
            return null;
        }
    }
}

/// <summary>
/// The names of the cookies that hold the session of the web application.
/// </summary>
public static class AuthCookieNames
{
    /// <summary>The access token (short-lived, readable by the server only).</summary>
    public const string AccessToken = "UserManagement.AccessToken";

    /// <summary>The refresh token (long-lived, used to obtain a new access token).</summary>
    public const string RefreshToken = "UserManagement.RefreshToken";
}
