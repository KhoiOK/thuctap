using SkiaSharp;

namespace UserManagement.Api.FileStorage;

/// <summary>
/// Detected image metadata: format, dimensions, and whether the stream looked like a real
/// image (magic bytes match). All values are derived from the byte stream alone, never
/// from the file extension or Content-Type header.
/// </summary>
public sealed record DetectedImage(string Format, int Width, int Height, bool StripExif);

/// <summary>
/// Result of validating an uploaded image. If <see cref="IsValid"/> is <c>false</c>,
/// <see cref="Error"/> contains a user-friendly message and <see cref="StatusCode"/>
/// is the appropriate HTTP status (400 / 415).
/// </summary>
public sealed class ImageValidationResult
{
    public bool IsValid { get; }
    public string? ContentType { get; }
    public DetectedImage? Image { get; }
    public string? Error { get; }
    public int StatusCode { get; }

    private ImageValidationResult(bool isValid, string? contentType, DetectedImage? image, string? error, int statusCode)
    {
        IsValid = isValid;
        ContentType = contentType;
        Image = image;
        Error = error;
        StatusCode = statusCode;
    }

    public static ImageValidationResult Success(string contentType, DetectedImage image)
        => new(true, contentType, image, null, 200);

    public static ImageValidationResult Invalid(string error, int statusCode = 400)
        => new(false, null, null, error, statusCode);
}

/// <summary>
/// Image validation pipeline (BR-09). It identifies the format from the magic bytes,
/// measures the dimensions, and rejects corrupt data. The output is a
/// <see cref="DetectedImage"/> so callers can build a server-side whitelist without
/// trusting client-supplied metadata.
///
/// <para>
/// <b>Why SkiaSharp and not ImageSharp.</b> ImageSharp 3.2.0+ requires a commercial
/// (or community) license key at <i>build</i> time, which blocks the Release/Docker
/// build of this service. SkiaSharp is MIT-licensed, has no known advisories, and
/// behaves equivalently on the untrusted-input path. The behavioural differences are
/// documented on <see cref="ValidateAsync"/>.
/// </para>
/// </summary>
public class ImageValidator
{
    private readonly long _maxFileSizeBytes;
    private readonly int _maxPixelSize;
    private readonly ILogger<ImageValidator> _logger;

    public ImageValidator(
        Microsoft.Extensions.Options.IOptions<FileStorageOptions> options,
        ILogger<ImageValidator> logger)
    {
        _maxFileSizeBytes = options.Value.MaxFileSizeBytes;
        _maxPixelSize = options.Value.MaxPixelSize > 0 ? options.Value.MaxPixelSize : 8000;
        _logger = logger;
    }

    /// <summary>
    /// Validates an uploaded image by:
    /// 1. Checking the file size against the configured limit.
    /// 2. Rewinding and probing the format via magic-byte detection.
    /// 3. Decoding the image so corrupt data is rejected and the dimensions are read.
    /// 4. Verifying the dimensions do not exceed the configured max pixel size.
    /// </summary>
    /// <param name="stream">The uploaded stream. Position is rewound before returning.</param>
    /// <param name="declaredContentType">Client-supplied Content-Type (used for hint only, never trusted).</param>
    public async Task<ImageValidationResult> ValidateAsync(Stream stream, string? declaredContentType, CancellationToken cancellationToken)
    {
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        // Size check first - cheaper than decoding the image.
        if (stream.CanSeek && stream.Length > _maxFileSizeBytes)
        {
            return ImageValidationResult.Invalid(
                $"Ảnh vượt quá dung lượng tối đa ({_maxFileSizeBytes:N0} bytes).",
                413);
        }

        // Read into a MemoryStream so we can probe the magic bytes and then decode the image.
        // The original stream is then returned to position 0 for the caller.
        byte[] bytes;
        if (stream is MemoryStream ms)
        {
            bytes = ms.ToArray();
        }
        else
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        if (bytes.LongLength > _maxFileSizeBytes)
        {
            return ImageValidationResult.Invalid(
                $"Ảnh vượt quá dung lượng tối đa ({_maxFileSizeBytes:N0} bytes).",
                413);
        }

        if (bytes.Length < 8)
        {
            return ImageValidationResult.Invalid("File ảnh không hợp lệ hoặc bị hỏng.", 415);
        }

        try
        {
            // The format is decided by the MAGIC BYTES, never by the extension or the
            // Content-Type header. A file that does not carry a recognisable JPEG or PNG
            // signature is rejected before it is handed to the decoder.
            var format = DetectFormatByMagicBytes(bytes);
            if (format is null)
            {
                return ImageValidationResult.Invalid(
                    "File không phải định dạng ảnh hợp lệ. Vui lòng tải lên JPG hoặc PNG.",
                    415);
            }

            var (contentType, canonicalFormat) = format.Value;

            // Full decode: this is what rejects a truncated / corrupt file. A header-only
            // probe would accept a file whose pixel data is missing.
            using var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null)
            {
                return ImageValidationResult.Invalid(
                    "File ảnh bị hỏng hoặc có nội dung không hợp lệ.",
                    415);
            }

            // SkiaSharp accepts a PNG whose IDAT stream was cut short (it decodes the
            // rows it got). ImageSharp rejected that case. The PNG IEND chunk marks the
            // end of the file, so its absence means the file is truncated.
            if (canonicalFormat == "png" && !HasPngEndChunk(bytes))
            {
                return ImageValidationResult.Invalid(
                    "File ảnh bị hỏng hoặc có nội dung không hợp lệ.",
                    415);
            }

            if (bitmap.Width > _maxPixelSize || bitmap.Height > _maxPixelSize)
            {
                return ImageValidationResult.Invalid(
                    $"Kích thước ảnh vượt quá giới hạn ({_maxPixelSize}x{_maxPixelSize} pixel).",
                    400);
            }

            return ImageValidationResult.Success(contentType,
                new DetectedImage(canonicalFormat, bitmap.Width, bitmap.Height, StripExif: true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Unexpected error validating image.");
            return ImageValidationResult.Invalid(
                "Không thể xử lý file ảnh. Vui lòng thử lại.",
                400);
        }
        finally
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }
        }
    }

    /// <summary>
    /// The format is derived from the magic bytes only. The client-supplied
    /// Content-Type is never trusted (BR-09).
    /// </summary>
    private static (string ContentType, string Format)? DetectFormatByMagicBytes(byte[] bytes)
    {
        // JPEG: FF D8 FF
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ("image/jpeg", "jpg");
        }

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return ("image/png", "png");
        }

        return null;
    }

    /// <summary>
    /// Checks that the PNG ends with the IEND chunk. A PNG whose IEND is missing was
    /// truncated, and SkiaSharp would still decode the rows it managed to read.
    /// </summary>
    private static bool HasPngEndChunk(byte[] bytes)
    {
        // The IEND chunk is the last 12 bytes of a well-formed PNG:
        // 4 bytes length (0), 4 bytes "IEND", 4 bytes CRC.
        if (bytes.Length < 12) return false;

        var tail = bytes.AsSpan(bytes.Length - 12, 12);
        return tail[4] == (byte)'I'
            && tail[5] == (byte)'E'
            && tail[6] == (byte)'N'
            && tail[7] == (byte)'D';
    }
}
