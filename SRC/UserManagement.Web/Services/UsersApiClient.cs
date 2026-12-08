using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UserManagement.Web.Services;

/// <summary>
/// Thrown when the API client itself cannot reach the Backend (network error, DNS,
/// timeout, TLS). Distinct from API-level errors (4xx/5xx with a Problem Details
/// body) which are surfaced as <see cref="ApiResult.Failure"/>.
/// </summary>
public sealed class ApiTransportException : Exception
{
    public ApiTransportException(string message, Exception inner) : base(message, inner) { }
}

public interface IUsersApiClient
{
    Task<ApiResult<PagedResultDto<UserListItemDto>>> ListAsync(
        string? keyword, int page, int pageSize, string sortBy, string sortOrder,
        CancellationToken cancellationToken = default);

    Task<ApiResult<UserDetailDto>> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ApiResult<UserDetailDto>> CreateAsync(UserUpsertRequest request, CancellationToken cancellationToken = default);

    Task<ApiResult<UserDetailDto>> UpdateAsync(Guid id, UserUpsertRequest request, CancellationToken cancellationToken = default);

    Task<ApiResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Undoes a soft-delete: the user becomes active again and the quarantined
    /// identity documents are restored (Phase 7).
    /// </summary>
    Task<ApiResult> RestoreAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the soft-deleted users (Phase 7). The listing is what makes the
    /// restore reachable from the UI.
    /// </summary>
    Task<ApiResult<PagedResultDto<DeletedUserListItemDto>>> ListDeletedAsync(
        int page, int pageSize, CancellationToken cancellationToken = default);

    // Identity documents

    Task<ApiResult<IReadOnlyList<IdentityDocumentListItemDto>>> ListDocumentsAsync(
        Guid userId, CancellationToken cancellationToken = default);

    Task<ApiResult<IdentityDocumentListItemDto>> GetDocumentAsync(
        Guid userId, Guid documentId, CancellationToken cancellationToken = default);

    Task<ApiResult<IdentityDocumentListItemDto>> CreateDocumentAsync(
        Guid userId, string documentType, string documentNumber,
        DateOnly? issuedDate, DateOnly? expiryDate,
        IFormFile? frontImage, IFormFile? backImage,
        CancellationToken cancellationToken = default);

    Task<ApiResult<IdentityDocumentListItemDto>> UpdateDocumentAsync(
        Guid userId, Guid documentId, string documentNumber,
        DateOnly? issuedDate, DateOnly? expiryDate,
        IFormFile? frontImage, IFormFile? backImage,
        CancellationToken cancellationToken = default);

    Task<ApiResult> DeleteDocumentAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The OCR processing history of a user, most recent first (Phase 9, F-03).
    /// </summary>
    /// <remarks>
    /// It is a list of <b>events</b>: it says what happened to each scan attempt,
    /// and it does NOT carry the recognised text or the extracted values.
    /// </remarks>
    Task<ApiResult<IReadOnlyList<OcrScanHistoryItemDto>>> GetOcrHistoryAsync(
        Guid userId, int limit = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams an identity document image (front/back). The MVC image proxy uses this to
    /// relay bytes from the API to the browser. Returns <c>null</c> if the API returns
    /// 404 or any non-2xx response.
    /// </summary>
    Task<HttpResponseMessage?> GetDocumentImageAsync(
        Guid userId, Guid documentId, string side,
        EntityTagHeaderValue? ifNoneMatch, CancellationToken cancellationToken = default);

    // OCR

    /// <summary>
    /// Scans the front and back images of an identity document and returns the extracted
    /// fields (API-12). Returns <c>null</c> when the OCR service is unavailable or the
    /// images could not be read - the caller then keeps the manual entry flow.
    /// </summary>
    /// <remarks>
    /// When the failure carries a <b>quality</b> (Phase 9, F-02), it is returned through
    /// <paramref name="quality"/>: an unreadable photo is exactly the case where the
    /// administrator needs to know WHY ("the photo is blurry" instead of "nothing could
    /// be read").
    /// </remarks>
    Task<OcrScanResponseDto?> ScanOcrAsync(
        Guid userId, string documentType,
        IFormFile? frontImage, IFormFile? backImage,
        OcrQualityDto? quality = null,
        CancellationToken cancellationToken = default);

    /// <summary>Confirms a scan and creates the identity document from it (API-13).</summary>
    Task<ApiResult<IdentityDocumentListItemDto>> ConfirmOcrAsync(
        Guid userId, OcrConfirmRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Previews the OCR result of the given images WITHOUT requiring a user and without
    /// persisting anything (API-12b). Used by the Quick Create flow to pre-fill the user
    /// form before the user record exists. Returns <c>null</c> when the OCR service is
    /// unavailable or the images could not be read - the caller then keeps the manual
    /// entry flow.
    /// </summary>
    /// <remarks>
    /// When the failure carries a <b>quality</b> (Phase 9, F-02), it is returned through
    /// <paramref name="quality"/>.
    /// </remarks>
    Task<OcrPreviewResponseDto?> PreviewOcrAsync(
        string documentType,
        IFormFile? frontImage, IFormFile? backImage,
        OcrQualityDto? quality = null,
        CancellationToken cancellationToken = default);

    // File storage (Phase 6)

    /// <summary>
    /// Fetches the reconciliation report of the file storage (API-14): the assets that
    /// live on the CDN but are not referenced by any live record, plus the deletions
    /// that are still queued. Returns <c>null</c> when the report is not available.
    /// </summary>
    Task<FileReconciliationDto?> GetReconciliationAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the counters of the durable deletion queue (API-15). Returns <c>null</c>
    /// when the counters are not available.
    /// </summary>
    Task<FileStorageQueueStatusDto?> GetFileStorageQueueStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Typed client for the Backend User/IdentityDocument API. Wraps HttpClient with
/// JSON serialization, Problem Details parsing, and translation to <see cref="ApiResult{T}"/>.
/// </summary>
public class UsersApiClient : IUsersApiClient
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly IApiClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<UsersApiClient> _logger;

    public UsersApiClient(
        IApiClient client,
        IHttpContextAccessor httpContextAccessor,
        ILogger<UsersApiClient> logger)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    /// <summary>
    /// The bearer token of the current request.
    ///
    /// <para>
    /// PHASE 1: every call to the API must carry the operator's access token. It is
    /// read from the HTTP-only cookie that the login action stored, so the token never
    /// travels through the browser's JavaScript and no call site has to pass it around.
    /// </para>
    /// </summary>
    private string? BearerToken
    {
        get
        {
            var context = _httpContextAccessor.HttpContext;
            return context?.Request.Cookies[AuthCookieNames.AccessToken];
        }
    }

    /// <summary>
    /// Adds the bearer token to a request. The "Authorization" header is never
    /// overwritten when the caller already set one.
    /// </summary>
    private void ApplyAuthorization(HttpRequestMessage request)
    {
        var token = BearerToken;
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    // ============== USERS ==============

    public async Task<ApiResult<PagedResultDto<UserListItemDto>>> ListAsync(
        string? keyword, int page, int pageSize, string sortBy, string sortOrder,
        CancellationToken cancellationToken = default)
    {
        var url = $"api/v1/users?page={page}&pageSize={pageSize}&sortBy={Uri.EscapeDataString(sortBy)}&sortOrder={Uri.EscapeDataString(sortOrder)}";
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            url += $"&keyword={Uri.EscapeDataString(keyword)}";
        }
        return await GetJsonAsync<PagedResultDto<UserListItemDto>>(url, cancellationToken);
    }

    public Task<ApiResult<UserDetailDto>> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => GetJsonAsync<UserDetailDto>($"api/v1/users/{id}", cancellationToken);

    public async Task<ApiResult<UserDetailDto>> CreateAsync(UserUpsertRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendJsonAsync(HttpMethod.Post, "api/v1/users", request, cancellationToken);
        return await ReadJsonAsync<UserDetailDto>(response, cancellationToken);
    }

    public async Task<ApiResult<UserDetailDto>> UpdateAsync(Guid id, UserUpsertRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendJsonAsync(HttpMethod.Put, $"api/v1/users/{id}", request, cancellationToken);
        return await ReadJsonAsync<UserDetailDto>(response, cancellationToken);
    }

    public async Task<ApiResult> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var response = await SendNoBodyAsync(HttpMethod.Delete, $"api/v1/users/{id}", cancellationToken);
        return await ReadNoBodyAsync(response);
    }

    /// <inheritdoc />
    public async Task<ApiResult> RestoreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var response = await SendNoBodyAsync(HttpMethod.Post, $"api/v1/users/{id}/restore", cancellationToken);
        return await ReadNoBodyAsync(response);
    }

    /// <inheritdoc />
    public Task<ApiResult<PagedResultDto<DeletedUserListItemDto>>> ListDeletedAsync(
        int page, int pageSize, CancellationToken cancellationToken = default)
        => GetJsonAsync<PagedResultDto<DeletedUserListItemDto>>(
            $"api/v1/users/deleted?page={page}&pageSize={pageSize}", cancellationToken);

    // ============== IDENTITY DOCUMENTS ==============

    public Task<ApiResult<IReadOnlyList<IdentityDocumentListItemDto>>> ListDocumentsAsync(Guid userId, CancellationToken cancellationToken = default)
        => GetJsonAsync<IReadOnlyList<IdentityDocumentListItemDto>>($"api/v1/users/{userId}/identity-documents", cancellationToken);

    public Task<ApiResult<IdentityDocumentListItemDto>> GetDocumentAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default)
        => GetJsonAsync<IdentityDocumentListItemDto>($"api/v1/users/{userId}/identity-documents/{documentId}", cancellationToken);

    public async Task<ApiResult<IdentityDocumentListItemDto>> CreateDocumentAsync(
        Guid userId, string documentType, string documentNumber,
        DateOnly? issuedDate, DateOnly? expiryDate,
        IFormFile? frontImage, IFormFile? backImage,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(documentType), "documentType");
        form.Add(new StringContent(documentNumber), "documentNumber");
        if (issuedDate is { } i) form.Add(new StringContent(i.ToString("yyyy-MM-dd")), "issuedDate");
        if (expiryDate is { } e) form.Add(new StringContent(e.ToString("yyyy-MM-dd")), "expiryDate");

        if (frontImage is { Length: > 0 })
        {
            var content = new StreamContent(frontImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(frontImage.ContentType ?? "application/octet-stream");
            form.Add(content, "frontImage", frontImage.FileName ?? "front.jpg");
        }
        if (backImage is { Length: > 0 })
        {
            var content = new StreamContent(backImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(backImage.ContentType ?? "application/octet-stream");
            form.Add(content, "backImage", backImage.FileName ?? "back.jpg");
        }

        var response = await SendMultipartAsync(HttpMethod.Post, $"api/v1/users/{userId}/identity-documents", form, cancellationToken);
        return await ReadJsonAsync<IdentityDocumentListItemDto>(response, cancellationToken);
    }

    public async Task<ApiResult<IdentityDocumentListItemDto>> UpdateDocumentAsync(
        Guid userId, Guid documentId, string documentNumber,
        DateOnly? issuedDate, DateOnly? expiryDate,
        IFormFile? frontImage, IFormFile? backImage,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(documentNumber), "documentNumber");
        if (issuedDate is { } i) form.Add(new StringContent(i.ToString("yyyy-MM-dd")), "issuedDate");
        if (expiryDate is { } e) form.Add(new StringContent(e.ToString("yyyy-MM-dd")), "expiryDate");

        if (frontImage is { Length: > 0 })
        {
            var content = new StreamContent(frontImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(frontImage.ContentType ?? "application/octet-stream");
            form.Add(content, "frontImage", frontImage.FileName ?? "front.jpg");
        }
        if (backImage is { Length: > 0 })
        {
            var content = new StreamContent(backImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(backImage.ContentType ?? "application/octet-stream");
            form.Add(content, "backImage", backImage.FileName ?? "back.jpg");
        }

        var response = await SendMultipartAsync(HttpMethod.Put, $"api/v1/users/{userId}/identity-documents/{documentId}", form, cancellationToken);
        return await ReadJsonAsync<IdentityDocumentListItemDto>(response, cancellationToken);
    }

    public async Task<ApiResult> DeleteDocumentAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default)
    {
        var response = await SendNoBodyAsync(HttpMethod.Delete, $"api/v1/users/{userId}/identity-documents/{documentId}", cancellationToken);
        return await ReadNoBodyAsync(response);
    }

    /// <summary>
    /// The OCR processing history of a user, most recent first (Phase 9, F-03).
    /// </summary>
    /// <remarks>
    /// It is a list of <b>events</b>: it says what happened to each scan attempt,
    /// and it does NOT carry the recognised text or the extracted values.
    /// </remarks>
    public Task<ApiResult<IReadOnlyList<OcrScanHistoryItemDto>>> GetOcrHistoryAsync(
        Guid userId, int limit = 50, CancellationToken cancellationToken = default)
        => GetJsonAsync<IReadOnlyList<OcrScanHistoryItemDto>>(
            $"api/v1/users/{userId}/identity-documents/ocr/history?limit={limit}", cancellationToken);

    public async Task<HttpResponseMessage?> GetDocumentImageAsync(
        Guid userId, Guid documentId, string side,
        EntityTagHeaderValue? ifNoneMatch, CancellationToken cancellationToken = default)
    {
        var url = $"api/v1/users/{userId}/identity-documents/{documentId}/images/{side}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (ifNoneMatch is not null)
        {
            request.Headers.IfNoneMatch.Add(ifNoneMatch);
        }
        ApplyAuthorization(request);
        try
        {
            var response = await _client.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // 304 Not Modified is a SUCCESS for a conditional request, but
            // HttpResponseMessage.IsSuccessStatusCode is false for it (only 2xx counts).
            // Treating it as an error made the proxy answer 404 instead of 304 and
            // dropped the ETag/Last-Modified headers along the way.
            if (response.StatusCode != HttpStatusCode.NotModified && !response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                // No body to stream - but the validators must survive so the controller
                // can send them back to the browser.
                var notModified = new HttpResponseMessage(HttpStatusCode.NotModified)
                {
                    Version = response.Version
                };
                CopyResponseHeaders(response, notModified);
                response.Dispose();
                return notModified;
            }

            // Detach the response from the HttpClient lifetime so the controller can stream it.
            var result = new HttpResponseMessage(response.StatusCode)
            {
                Content = new StreamContent(await response.Content.ReadAsStreamAsync(cancellationToken)),
                Version = response.Version
            };
            CopyResponseHeaders(response, result);
            return result;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Transport error fetching identity document image for {UserId}/{DocumentId}.", userId, documentId);
            return null;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Timeout fetching identity document image for {UserId}/{DocumentId}.", userId, documentId);
            return null;
        }
    }

    /// <summary>
    /// Copies the caching validators (ETag, Last-Modified, Cache-Control) and the content
    /// type from the API response to the response we hand back to the MVC controller.
    /// </summary>
    private static void CopyResponseHeaders(HttpResponseMessage source, HttpResponseMessage target)
    {
        if (source.Headers.ETag is not null)
        {
            target.Headers.ETag = source.Headers.ETag;
        }

        // Last-Modified is a content header; Cache-Control is a response header.
        if (source.Content.Headers.LastModified is { } lastModified)
        {
            target.Content.Headers.LastModified = lastModified;
        }
        if (source.Headers.CacheControl is { } cacheControl)
        {
            target.Headers.CacheControl = cacheControl;
        }

        // The content type must survive too - the API serves JPEG *and* PNG, and a
        // mislabelled image would be rendered (or rejected) by the browser.
        if (source.Content.Headers.ContentType is { } contentType && target.Content is not null)
        {
            target.Content.Headers.ContentType = contentType;
        }
    }

    // ============== OCR ==============

    public async Task<OcrScanResponseDto?> ScanOcrAsync(
        Guid userId, string documentType,
        IFormFile? frontImage, IFormFile? backImage,
        OcrQualityDto? quality = null,
        CancellationToken cancellationToken = default)
    {
        using var form = BuildOcrForm(documentType, frontImage, backImage);

        HttpResponseMessage response;
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"api/v1/users/{userId}/identity-documents/ocr/scan")
            {
                Content = form
            };
            ApplyAuthorization(request);
            response = await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during OCR scan for user {UserId}.", userId);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var problem = await TryReadProblemAsync(response, cancellationToken);
                _logger.LogWarning("OCR scan failed with status {Status}: {Title}", (int)response.StatusCode, problem?.Title);

                // The quality of the photo travels with the failure (Phase 9, F-02).
                // An unreadable photo is exactly the case where the user needs to
                // know WHY, so it must not be dropped here.
                quality = problem?.Quality;

                return null;
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<OcrScanResponseDto>(JsonOpts, cancellationToken);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse the OCR scan response.");
                return null;
            }
        }
    }

    public async Task<OcrPreviewResponseDto?> PreviewOcrAsync(
        string documentType,
        IFormFile? frontImage, IFormFile? backImage,
        OcrQualityDto? quality = null,
        CancellationToken cancellationToken = default)
    {
        using var form = BuildOcrForm(documentType, frontImage, backImage);

        HttpResponseMessage response;
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/identity-documents/ocr/preview")
            {
                Content = form
            };
            ApplyAuthorization(request);
            response = await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during the OCR preview.");
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var problem = await TryReadProblemAsync(response, cancellationToken);
                _logger.LogWarning("OCR preview failed with status {Status}: {Title}", (int)response.StatusCode, problem?.Title);

                // The quality of the photo travels with the failure (Phase 9, F-02).
                quality = problem?.Quality;

                return null;
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<OcrPreviewResponseDto>(JsonOpts, cancellationToken);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse the OCR preview response.");
                return null;
            }
        }
    }

    // ============ File storage (Phase 6) ============

    /// <inheritdoc />
    public async Task<FileReconciliationDto?> GetReconciliationAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetJsonAsync<FileReconciliationDto>(
            "api/v1/admin/file-storage/reconciliation", cancellationToken);

        return result.IsSuccess ? result.Value : null;
    }

    /// <inheritdoc />
    public async Task<FileStorageQueueStatusDto?> GetFileStorageQueueStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await GetJsonAsync<FileStorageQueueStatusDto>(
            "api/v1/admin/file-storage/queue-status", cancellationToken);

        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>
    /// Builds the multipart payload shared by API-12 (scan) and API-12b (preview).
    /// </summary>
    private static MultipartFormDataContent BuildOcrForm(
        string documentType, IFormFile? frontImage, IFormFile? backImage)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(documentType), "documentType");

        if (frontImage is { Length: > 0 })
        {
            var content = new StreamContent(frontImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(frontImage.ContentType ?? "application/octet-stream");
            form.Add(content, "frontImage", frontImage.FileName ?? "front.jpg");
        }
        if (backImage is { Length: > 0 })
        {
            var content = new StreamContent(backImage.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(backImage.ContentType ?? "application/octet-stream");
            form.Add(content, "backImage", backImage.FileName ?? "back.jpg");
        }

        return form;
    }

    public async Task<ApiResult<IdentityDocumentListItemDto>> ConfirmOcrAsync(
        Guid userId, OcrConfirmRequest request, CancellationToken cancellationToken = default)
    {
        var response = await SendJsonAsync(HttpMethod.Post, $"api/v1/users/{userId}/identity-documents/ocr/confirm", request, cancellationToken);
        return await ReadJsonAsync<IdentityDocumentListItemDto>(response, cancellationToken);
    }

    // ============== internals ==============

    private async Task<ApiResult<T>> GetJsonAsync<T>(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthorization(request);
            var response = await _client.HttpClient.SendAsync(request, cancellationToken);
            return await ReadJsonAsync<T>(response, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during GET {Url}", url);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendJsonAsync<T>(HttpMethod method, string url, T body, CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonSerializer.Serialize(body, JsonOpts);
            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var request = new HttpRequestMessage(method, url) { Content = content };
            ApplyAuthorization(request);
            return await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during {Method} {Url}", method, url);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendMultipartAsync(HttpMethod method, string url, HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            var request = new HttpRequestMessage(method, url) { Content = content };
            ApplyAuthorization(request);
            return await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during {Method} {Url}", method, url);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }
    }

    private async Task<HttpResponseMessage> SendNoBodyAsync(HttpMethod method, string url, CancellationToken cancellationToken)
    {
        try
        {
            var request = new HttpRequestMessage(method, url);
            ApplyAuthorization(request);
            return await _client.HttpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Transport error during {Method} {Url}", method, url);
            throw new ApiTransportException("Không thể kết nối tới máy chủ API.", ex);
        }
    }

    private async Task<ApiResult<T>> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            try
            {
                var value = await response.Content.ReadFromJsonAsync<T>(JsonOpts, cancellationToken);
                if (value is null)
                {
                    return ApiResult<T>.Failure((int)response.StatusCode,
                        new ProblemDetailsDto(null, "Phản hồi rỗng từ máy chủ.", (int)response.StatusCode, null, null, null, null));
                }
                return ApiResult<T>.Ok(value, (int)response.StatusCode);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Failed to parse API response for {Status}", response.StatusCode);
                return ApiResult<T>.Failure((int)response.StatusCode,
                    new ProblemDetailsDto(null, "Phản hồi từ máy chủ không hợp lệ.", (int)response.StatusCode, ex.Message, null, null, null));
            }
        }

        var problem = await TryReadProblemAsync(response, cancellationToken);
        return ApiResult<T>.Failure((int)response.StatusCode, problem);
    }

    private async Task<ApiResult> ReadNoBodyAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return ApiResult.Ok((int)response.StatusCode);
        }
        var problem = await TryReadProblemAsync(response, CancellationToken.None);
        return ApiResult.Failure((int)response.StatusCode, problem);
    }

    private async Task<ProblemDetailsDto?> TryReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            // Problem Details can be either application/problem+json or application/json.
            if (response.Content.Headers.ContentType?.MediaType is "application/problem+json" or "application/json")
            {
                return await response.Content.ReadFromJsonAsync<ProblemDetailsDto>(JsonOpts, cancellationToken);
            }
            // Otherwise, fall back to a synthesized ProblemDetails from the body.
            var raw = await response.Content.ReadAsStringAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(raw)
                ? null
                : new ProblemDetailsDto(null, null, (int)response.StatusCode, raw, null, null, null);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse Problem Details body.");
            return null;
        }
    }
}
