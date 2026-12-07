using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace UserManagement.Api.FileStorage;

/// <summary>
/// Cloudinary implementation of <see cref="ICloudinaryStorage"/> built on raw HTTP
/// (<c>HttpClient</c> + SHA-1 request signing) instead of the vendor SDK. This keeps the
/// dependency footprint small, gives exact control over the multipart payload and makes
/// the class easy to test with a mocked <c>HttpMessageHandler</c>.
/// </summary>
/// <remarks>
/// Reference: <c>OCR-Cloudinary-Spec.md</c> §4.
/// </remarks>
public class CloudinaryStorage : ICloudinaryStorage
{
    private readonly HttpClient _http;
    private readonly CloudinaryOptions _options;
    private readonly ILogger<CloudinaryStorage> _logger;

    public CloudinaryStorage(
        HttpClient http,
        IOptions<CloudinaryOptions> options,
        ILogger<CloudinaryStorage> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.CloudName)
        && !string.IsNullOrWhiteSpace(_options.ApiKey)
        && !string.IsNullOrWhiteSpace(_options.ApiSecret);

    /// <summary>
    /// Whether assets are stored with Cloudinary's <c>authenticated</c> type, i.e. they
    /// are only reachable through a signed delivery URL.
    /// </summary>
    private bool SecureDelivery => _options.UseSecureDelivery;

    // =================== Upload ===================

    public async Task<CloudinaryUploadResult> UploadAsync(
        string folder,
        string fileNamePrefix,
        Stream source,
        string contentType,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        if (source is null) throw new ArgumentNullException(nameof(source));

        if (source.CanSeek)
        {
            source.Position = 0;
        }

        var extension = ResolveExtension(contentType);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var targetFolder = BuildFolderPath(folder);

        // The asset name is explicit so the public id stays meaningful (and keeps the
        // side prefix) instead of being a random hash. It deliberately carries NO
        // extension: Cloudinary stores the format separately, and a public id that
        // already ends in ".png" would need a doubled extension in the delivery URL.
        //
        // The prefix is NORMALIZED first (Phase 6): it comes from the caller and it
        // ends up in the public id, which ends up in a URL and in a CDN path. An
        // unsanitized prefix could inject a path segment, a query string or a
        // control character into it.
        var assetName = $"{NormalizeAssetPrefix(fileNamePrefix)}-{Guid.NewGuid():N}";

        // Cloudinary signs EVERY parameter sent in the body except `file`, `cloud_name`,
        // `resource_type` and `api_key`, and it verifies the exact `name=value` pairs.
        // So the dictionary below is the single source of truth: the same entries are
        // hashed and the same entries are posted. Keeping them apart caused an
        // "Invalid Signature" error (allowed_formats was duplicated in the form).
        var signedParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["allowed_formats"] = string.Join(",", _options.AllowedFormats),
            ["folder"] = targetFolder,
            ["public_id"] = assetName,
            ["timestamp"] = timestamp,
            ["use_filename"] = "false",
            ["unique_filename"] = "false"
        };
        if (SecureDelivery)
        {
            // `type=authenticated` is what actually protects the asset. `access_mode`
            // is ignored by the API and would leave the image publicly readable.
            // Every later call (rename, destroy) must repeat it, otherwise Cloudinary
            // looks for an asset of type `upload` and does not find it.
            signedParams["type"] = "authenticated";
        }

        using var form = new MultipartFormDataContent();
        var fileContent = new StreamContent(source);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(fileContent, "file", $"{assetName}{extension}");

        form.Add(new StringContent(_options.ApiKey), "api_key");
        form.Add(new StringContent(ComputeSignature(signedParams)), "signature");
        foreach (var (key, value) in signedParams)
        {
            form.Add(new StringContent(value), key);
        }

        using var response = await _http.PostAsync(BuildApiUrl("image/upload"), form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Cloudinary returns a JSON body like {"error":{"message":"Invalid cloud_name cccd"}}.
            // Surfacing that message is the difference between "401" and a fixable config error.
            var detail = ExtractErrorMessage(body);
            _logger.LogError("Cloudinary upload failed with status {Status}: {Detail}", (int)response.StatusCode, detail);
            throw new CloudinaryException(BuildMessage(
                "upload", (int)response.StatusCode, detail, _options.CloudName));
        }

        var payload = System.Text.Json.JsonSerializer.Deserialize<CloudinaryUploadResponse>(body)
            ?? throw new CloudinaryException("Cloudinary returned an empty upload response.");

        if (string.IsNullOrWhiteSpace(payload.PublicId))
        {
            throw new CloudinaryException("Cloudinary did not return a public id for the uploaded asset.");
        }

        return new CloudinaryUploadResult(
            payload.PublicId,
            payload.Version,
            ResolveContentType(payload.Format),
            payload.Bytes,
            payload.Width,
            payload.Height);
    }

    // =================== Move ===================

    public async Task<CloudinaryUploadResult> MoveAsync(
        string sourcePublicId,
        string targetFolder,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(sourcePublicId))
        {
            throw new ArgumentException("Source public id is required.", nameof(sourcePublicId));
        }

        var targetFolderPath = BuildFolderPath(targetFolder);
        var targetPublicId = $"{targetFolderPath}/{Path.GetFileName(sourcePublicId)}";

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        // Same rule as upload: the signed set and the posted set must be identical.
        var signedParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["from_public_id"] = sourcePublicId,
            ["to_public_id"] = targetPublicId,
            ["overwrite"] = "false",
            ["timestamp"] = timestamp
        };
        if (_options.AutoInvalidate)
        {
            signedParams["invalidate"] = "true";
        }
        if (SecureDelivery)
        {
            // The source asset lives under type `authenticated`; without repeating the
            // type Cloudinary looks for an `upload` asset and answers "Resource not found".
            signedParams["type"] = "authenticated";
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(_options.ApiKey), "api_key");
        form.Add(new StringContent(ComputeSignature(signedParams)), "signature");
        foreach (var (key, value) in signedParams)
        {
            form.Add(new StringContent(value), key);
        }

        using var response = await _http.PostAsync(BuildApiUrl("image/rename"), form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var detail = ExtractErrorMessage(body);
            _logger.LogError("Cloudinary rename failed with status {Status}: {Detail}", (int)response.StatusCode, detail);
            throw new CloudinaryException(BuildMessage(
                "rename", (int)response.StatusCode, detail, _options.CloudName));
        }

        var payload = System.Text.Json.JsonSerializer.Deserialize<CloudinaryUploadResponse>(body)
            ?? throw new CloudinaryException("Cloudinary returned an empty rename response.");

        return new CloudinaryUploadResult(
            string.IsNullOrWhiteSpace(payload.PublicId) ? targetPublicId : payload.PublicId,
            payload.Version,
            ResolveContentType(payload.Format),
            payload.Bytes,
            payload.Width,
            payload.Height);
    }

    // =================== Delete ===================

    public async Task<IReadOnlyList<string>> DeleteAsync(
        IEnumerable<string> publicIds,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();

        var failed = new List<string>();

        foreach (var publicId in publicIds.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
        {
            try
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

                // Same rule as upload: signed set == posted set.
                var signedParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["public_id"] = publicId,
                    ["timestamp"] = timestamp
                };
                if (_options.AutoInvalidate)
                {
                    signedParams["invalidate"] = "true";
                }
                if (SecureDelivery)
                {
                    // Without the matching type the destroy silently reports "not found"
                    // and the image stays on the CDN forever.
                    signedParams["type"] = "authenticated";
                }

                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(_options.ApiKey), "api_key");
                form.Add(new StringContent(ComputeSignature(signedParams)), "signature");
                foreach (var (key, value) in signedParams)
                {
                    form.Add(new StringContent(value), key);
                }

                using var response = await _http.PostAsync(BuildApiUrl("image/destroy"), form, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    failed.Add(publicId);
                    var detail = ExtractErrorMessage(await response.Content.ReadAsStringAsync(cancellationToken));
                    _logger.LogWarning(
                        "Cloudinary destroy for {PublicId} returned {Status}: {Detail}",
                        publicId, (int)response.StatusCode, detail);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                failed.Add(publicId);
                _logger.LogWarning(ex, "Failed to delete Cloudinary asset {PublicId}.", publicId);
            }
        }

        return failed;
    }

    // =================== Read ===================

    public string BuildDeliveryUrl(string publicId)
    {
        if (string.IsNullOrWhiteSpace(publicId))
        {
            return string.Empty;
        }

        if (!SecureDelivery)
        {
            return $"https://res.cloudinary.com/{_options.CloudName}/image/upload/{publicId}";
        }

        // `image/authenticated` assets are NOT publicly readable: Cloudinary answers 401
        // for an unsigned URL. The URL therefore has to carry a signature computed from
        // the public id and the API secret.
        var signature = ComputeDeliverySignature(publicId);
        return $"https://res.cloudinary.com/{_options.CloudName}/image/authenticated/s--{signature}--/{publicId}";
    }

    /// <summary>
    /// Computes the signature embedded in a delivery URL.
    /// </summary>
    /// <remarks>
    /// Cloudinary's delivery URL signature is the base64url encoded SHA-1 digest of
    /// the public id concatenated with the API secret, truncated to the first 8
    /// characters (<c>s--{signature}--</c>). The API secret is appended with no
    /// delimiter, exactly like the API request signature.
    /// </remarks>
    internal static string ComputeDeliverySignature(string publicId, string apiSecret)
    {
        var toHash = publicId + apiSecret;
        var digest = SHA1.HashData(Encoding.UTF8.GetBytes(toHash));

        // Cloudinary uses the URL-safe base64 alphabet and keeps the padding.
        var encoded = Convert.ToBase64String(digest)
            .Replace('+', '-')
            .Replace('/', '_');

        return encoded[..8];
    }

    private string ComputeDeliverySignature(string publicId)
        => ComputeDeliverySignature(publicId, _options.ApiSecret);

    public async Task<CloudinaryDownloadResult?> DownloadAsync(string publicId, CancellationToken cancellationToken)
    {
        EnsureConfigured();

        if (string.IsNullOrWhiteSpace(publicId))
        {
            return null;
        }

        // `ResponseHeadersRead` is the important part: the body is NOT buffered by
        // the handler, it is read as it arrives. The default (`ResponseContentRead`)
        // would pull the whole image into memory before the first byte is served,
        // so N concurrent image views would hold N x the size of an image.
        using var response = await _http.GetAsync(
            BuildDeliveryUrl(publicId),
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Cloudinary download for {PublicId} returned {Status}.", publicId, (int)response.StatusCode);
            return null;
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
        var declaredLength = response.Content.Headers.ContentLength;

        // The cap protects the server from an asset that is far bigger than any
        // identity document. The limit is checked BEFORE the body is read, so an
        // oversized asset is refused without downloading it.
        var maxBytes = _options.MaxDownloadBytes;
        if (declaredLength is > 0 && declaredLength > maxBytes)
        {
            _logger.LogWarning(
                "The Cloudinary asset {PublicId} declares {Length} bytes, which is over the limit of {Limit} bytes.",
                publicId,
                declaredLength,
                maxBytes);

            return null;
        }

        await using var remote = await response.Content.ReadAsStreamAsync(cancellationToken);

        // The copy is bounded as well: a response that lies about its length (or a
        // chunked one that never ends) is cut off at the limit instead of filling
        // the RAM.
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;

        while (true)
        {
            var read = await remote.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                _logger.LogWarning(
                    "The Cloudinary asset {PublicId} is larger than the limit of {Limit} bytes and was cut off.",
                    publicId,
                    maxBytes);

                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        buffer.Position = 0;

        return new CloudinaryDownloadResult(buffer, contentType, buffer.Length, 0);
    }

    // =================== List ===================

    /// <summary>
    /// Lists the assets under a folder through the Cloudinary "resources" admin API.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The endpoint is <c>GET /resources/image/{type}/{folder}</c> and it is signed
    /// exactly like the other calls - the signature covers the query parameters
    /// (<c>max_results</c>, <c>next_cursor</c>). It returns the assets of the given
    /// delivery type, so the <c>authenticated</c> type must be passed when the secure
    /// delivery is enabled - otherwise the listing would show nothing.
    /// </para>
    /// <para>
    /// The method never throws. A failed listing is a diagnostic that could not be
    /// produced, not a business failure, and it must not break the reconciliation job.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<CloudinaryAssetInfo>> ListAssetsAsync(
        string folder,
        int maxResults = 200,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return Array.Empty<CloudinaryAssetInfo>();
        }

        if (maxResults is <= 0 or > 500)
        {
            maxResults = 200;
        }

        var targetFolder = BuildFolderPath(folder);
        var type = SecureDelivery ? "authenticated" : "upload";

        try
        {
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["max_results"] = maxResults.ToString(CultureInfo.InvariantCulture)
            };

            var signature = ComputeSignature(query);
            var queryString = string.Join("&", query.Select(p => $"{p.Key}={p.Value}"))
                             + $"&api_key={_options.ApiKey}&signature={signature}";

            var path = $"v1_1/{_options.CloudName}/resources/image/{type}/{targetFolder}";

            using var response = await _http.GetAsync(
                $"https://api.cloudinary.com/{path}?{queryString}",
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "The Cloudinary asset listing of the folder {Folder} returned {Status}. The reconciliation report will be incomplete.",
                    targetFolder,
                    (int)response.StatusCode);
                return Array.Empty<CloudinaryAssetInfo>();
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            return ParseAssetList(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "The Cloudinary asset listing of the folder {Folder} failed.", targetFolder);
            return Array.Empty<CloudinaryAssetInfo>();
        }
    }

    /// <summary>
    /// Parses the payload of the "resources" endpoint into the asset list.
    /// </summary>
    internal static IReadOnlyList<CloudinaryAssetInfo> ParseAssetList(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<CloudinaryAssetInfo>();
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("resources", out var resources)
                || resources.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return Array.Empty<CloudinaryAssetInfo>();
            }

            var assets = new List<CloudinaryAssetInfo>();

            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    continue;
                }

                if (!resource.TryGetProperty("public_id", out var publicId)
                    || publicId.ValueKind != System.Text.Json.JsonValueKind.String)
                {
                    continue;
                }

                var format = resource.TryGetProperty("format", out var formatElement)
                             && formatElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? formatElement.GetString()
                    : null;

                var bytes = resource.TryGetProperty("bytes", out var bytesElement)
                            && bytesElement.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? bytesElement.GetInt64()
                    : 0L;

                DateTimeOffset? createdAt = null;
                if (resource.TryGetProperty("created_at", out var createdElement)
                    && createdElement.ValueKind == System.Text.Json.JsonValueKind.String
                    && DateTimeOffset.TryParse(createdElement.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                {
                    createdAt = parsed;
                }

                assets.Add(new CloudinaryAssetInfo(publicId.GetString()!, format, bytes, createdAt));
            }

            return assets;
        }
        catch (System.Text.Json.JsonException)
        {
            return Array.Empty<CloudinaryAssetInfo>();
        }
    }

    // =================== helpers ===================
    /// <summary>
    /// Extracts the human-readable message from a Cloudinary error payload
    /// (<c>{"error":{"message":"..."}}</c>). Returns an empty string when the body is
    /// not a recognisable Cloudinary error, so callers can always append it safely.
    /// </summary>
    internal static string ExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == System.Text.Json.JsonValueKind.Object
                    && error.TryGetProperty("message", out var message)
                    && message.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return message.GetString() ?? string.Empty;
                }
                if (error.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return error.GetString() ?? string.Empty;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON (e.g. Cloudinary's HTML 404 page) - fall through.
        }

        return string.Empty;
    }

    /// <summary>
    /// Computes the Cloudinary request signature.
    /// </summary>
    /// <remarks>
    /// Cloudinary's rule (https://cloudinary.com/documentation/authentication_signatures):
    /// take every parameter sent in the POST body except <c>file</c>, <c>cloud_name</c>,
    /// <c>resource_type</c> and <c>api_key</c>, include <c>timestamp</c>, build
    /// <c>name=value</c> pairs sorted alphabetically, join them with <c>&amp;</c>, append
    /// the API secret with no delimiter, then hash.
    ///
    /// Signature version 2 (the Cloudinary default) escapes only the ampersand inside a
    /// value (<c>&amp;</c> to <c>%26</c>) to prevent parameter smuggling. Nothing else is
    /// escaped - in particular <c>,</c> and <c>/</c> stay literal.
    /// </remarks>
    internal static string ComputeSignature(IReadOnlyDictionary<string, string> parameters, string apiSecret)
    {
        var payload = string.Join("&", parameters
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key}={p.Value.Replace("&", "%26", StringComparison.Ordinal)}"));

        var toHash = payload + apiSecret;
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(toHash));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private string ComputeSignature(IReadOnlyDictionary<string, string> parameters)
        => ComputeSignature(parameters, _options.ApiSecret);

    /// <summary>
    /// Normalizes the prefix of an asset name so it is safe to use inside a public id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The public id ends up in a delivery URL and in a CDN path, so the prefix must
    /// not be able to escape its folder or smuggle a query string into the URL.
    /// Everything that is not a letter, a digit, a dash or an underscore is replaced
    /// by a dash, and the result is truncated.
    /// </para>
    /// <para>
    /// An empty or fully stripped prefix becomes <c>asset</c>, so the name is never
    /// empty.
    /// </para>
    /// </remarks>
    internal static string NormalizeAssetPrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return "asset";
        }

        var builder = new System.Text.StringBuilder(prefix.Length);
        var lastWasDash = false;

        foreach (var ch in prefix.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                builder.Append(ch);
                lastWasDash = false;
                continue;
            }

            // Every run of invalid characters becomes ONE dash, so the name does not
            // end up with a long tail of dashes.
            if (!lastWasDash)
            {
                builder.Append('-');
                lastWasDash = true;
            }
        }

        var normalized = builder.ToString().Trim('-', '_');

        if (normalized.Length == 0)
        {
            return "asset";
        }

        return normalized.Length > 40 ? normalized[..40] : normalized;
    }

    private string BuildFolderPath(string folder)
    {
        var root = NormalizeFolderSegment(_options.Folder);
        var child = NormalizeFolderSegment(folder);

        if (string.IsNullOrEmpty(child))
        {
            return root;
        }
        if (string.IsNullOrEmpty(root))
        {
            return child;
        }
        return $"{root}/{child}";
    }

    /// <summary>
    /// Normalizes a folder path so it cannot escape its root or smuggle a query
    /// string into the URL (Phase 6).
    /// </summary>
    /// <remarks>
    /// The path is split on the slash, every segment is sanitized the same way as the
    /// asset prefix, and the segments that become empty are dropped. The result never
    /// starts with a slash and never contains a <c>..</c>.
    /// </remarks>
    internal static string NormalizeFolderSegment(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return string.Empty;
        }

        var segments = folder
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeAssetPrefix)
            .Where(s => !string.IsNullOrEmpty(s) && s != "asset")
            .ToList();

        return string.Join('/', segments);
    }

    private string BuildApiUrl(string endpoint)
        => $"https://api.cloudinary.com/v1_1/{_options.CloudName}/{endpoint}";

    /// <summary>
    /// Builds a full error message: what failed, the status code, the detail Cloudinary
    /// returned and - when the detail points at a config problem - a concrete hint.
    /// </summary>
    private static string BuildMessage(string operation, int statusCode, string detail, string cloudName)
    {
        var message = $"Cloudinary {operation} failed with status {statusCode}.";
        if (!string.IsNullOrWhiteSpace(detail))
        {
            message += $" {detail}";
        }

        var hint = BuildHint(detail, cloudName);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            message += $" {hint}";
        }

        return message;
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new CloudinaryException(
                "Cloudinary chưa được cấu hình. Thiết lập Cloudinary:CloudName, Cloudinary:ApiKey và Cloudinary:ApiSecret.");
        }
    }

    /// <summary>
    /// Turns Cloudinary's terse 401 messages into an actionable hint. The most common
    /// cause of a 401 that is NOT a bad secret is a wrong <c>CloudName</c>: Cloudinary
    /// validates the api_key/secret pair first and then reports "Invalid cloud_name"
    /// or "cloud_name mismatch" when the key belongs to a different product environment.
    /// </summary>
    internal static string BuildHint(string detail, string cloudName)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return string.Empty;
        }

        if (detail.Contains("cloud_name", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("mismatch", StringComparison.OrdinalIgnoreCase))
        {
            return $"Kiểm tra lại Cloudinary:CloudName (hiện tại: '{cloudName}'). "
                 + "Cloud name nằm trên trang API Keys của Cloudinary Console và phải đi kèm đúng api_key.";
        }

        if (detail.Contains("Invalid Signature", StringComparison.OrdinalIgnoreCase))
        {
            return "Chữ ký không hợp lệ - kiểm tra lại Cloudinary:ApiSecret.";
        }

        return string.Empty;
    }

    private static string ResolveExtension(string contentType) => contentType switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => ".jpg"
    };

    private static string ResolveContentType(string? format) => format?.ToUpperInvariant() switch
    {
        "PNG" => "image/png",
        _ => "image/jpeg"
    };

    private sealed class CloudinaryUploadResponse
    {
        // Cloudinary uses snake_case in its JSON payloads.
        [System.Text.Json.Serialization.JsonPropertyName("public_id")]
        public string? PublicId { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("version")]
        public long Version { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("format")]
        public string? Format { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("bytes")]
        public long Bytes { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("width")]
        public int Width { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("height")]
        public int Height { get; set; }
    }
}

/// <summary>Raised when a Cloudinary API call fails.</summary>
public class CloudinaryException : Exception
{
    public CloudinaryException(string message) : base(message) { }
    public CloudinaryException(string message, Exception inner) : base(message, inner) { }
}
