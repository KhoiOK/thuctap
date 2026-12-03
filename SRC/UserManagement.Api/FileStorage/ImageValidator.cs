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

            // ---- the dimensions are probed from the HEADER, before the decode ----
            //
            // The decode is the expensive step, and it is also the dangerous one: a
            // small file can declare a huge size in its header and make the decoder
            // allocate gigabytes ("a decompression bomb"). Reading the dimensions
            // from the header first rejects such a file without ever decoding it.
            var probed = ProbeDimensions(bytes, canonicalFormat);
            if (probed is not null
                && (probed.Value.Width > _maxPixelSize || probed.Value.Height > _maxPixelSize))
            {
                return ImageValidationResult.Invalid(
                    $"Kích thước ảnh vượt quá giới hạn ({_maxPixelSize}x{_maxPixelSize} pixel).",
                    400);
            }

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

            // The same problem exists for a JPEG, and SkiaSharp is even more
            // forgiving there: it decodes a JPEG whose entropy-coded data was cut
            // short and returns a bitmap with the RIGHT dimensions, so the corrupt
            // file would silently reach the OCR engine (and the CDN).
            //
            // A well-formed JPEG ends with the EOI marker (FF D9). Without it the
            // file was truncated. The marker is checked on the raw bytes, so no
            // decode is needed for the decision.
            if (canonicalFormat == "jpg" && !HasJpegEndMarker(bytes))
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
    /// Reads the dimensions of the image from its HEADER, without decoding the
    /// pixel data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a PNG the dimensions are in the IHDR chunk (bytes 16-23), which is
    /// always the first chunk of the file.
    /// </para>
    /// <para>
    /// For a JPEG the dimensions live in a SOF marker, which is NOT at a fixed
    /// offset: the file is walked segment by segment until the marker is found.
    /// Only the segments BEFORE the SOS marker are scanned, so the scan is
    /// bounded by the size of the header.
    /// </para>
    /// <para>
    /// Returns <c>null</c> when the dimensions cannot be read - the caller then
    /// falls back to the dimensions of the decoded bitmap. The method never
    /// throws: a malformed header is not an error here, the decode decides.
    /// </para>
    /// </remarks>
    private static (int Width, int Height)? ProbeDimensions(byte[] bytes, string format)
    {
        try
        {
            return format switch
            {
                "png" => ProbePngDimensions(bytes),
                "jpg" => ProbeJpegDimensions(bytes),
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the width and the height out of the IHDR chunk of a PNG. The IHDR is
    /// always the first chunk: 8 bytes of signature, 4 bytes of length, 4 bytes
    /// of type, then the width and the height as two big-endian 32-bit values.
    /// </summary>
    private static (int Width, int Height)? ProbePngDimensions(byte[] bytes)
    {
        // 8 (signature) + 4 (length) + 4 (type) + 8 (dimensions) = 24.
        if (bytes.Length < 24)
        {
            return null;
        }

        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];

        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return (width, height);
    }

    /// <summary>
    /// Walks the segments of a JPEG until it finds the SOF marker that carries
    /// the dimensions.
    /// </summary>
    /// <remarks>
    /// The markers that hold the frame header are SOF0-SOF15, except the four
    /// that are not frame headers (DHT = 0xC4, JPG = 0xC8 and DAC = 0xCC).
    /// </remarks>
    private static (int Width, int Height)? ProbeJpegDimensions(byte[] bytes)
    {
        var index = 2; // the SOI marker was already checked

        while (index + 3 < bytes.Length)
        {
            if (bytes[index] != 0xFF)
            {
                index++;
                continue;
            }

            var marker = bytes[index + 1];

            // The stand-alone markers have no length field.
            if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                index += 2;
                continue;
            }

            // The start of the scan: the frame headers are all before it.
            if (marker == 0xDA)
            {
                return null;
            }

            if (index + 3 >= bytes.Length)
            {
                return null;
            }

            var segmentLength = (bytes[index + 2] << 8) | bytes[index + 3];

            var isFrameHeader = marker >= 0xC0 && marker <= 0xCF
                && marker != 0xC4
                && marker != 0xC8
                && marker != 0xCC;

            if (isFrameHeader)
            {
                // The segment holds: length (2), precision (1), height (2),
                // width (2) and the number of components (1).
                if (index + 9 >= bytes.Length)
                {
                    return null;
                }

                var height = (bytes[index + 5] << 8) | bytes[index + 6];
                var width = (bytes[index + 7] << 8) | bytes[index + 8];

                if (width <= 0 || height <= 0)
                {
                    return null;
                }

                return (width, height);
            }

            if (segmentLength < 2)
            {
                return null;
            }

            index += 2 + segmentLength;
        }

        return null;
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

    /// <summary>
    /// Checks that the JPEG ends with the EOI marker (FF D9).
    /// </summary>
    /// <remarks>
    /// A JPEG file ends with the "End Of Image" marker. The file may carry trailing
    /// bytes after it (some encoders append metadata), so the marker is searched from
    /// the end rather than only checked at the very last position.
    ///
    /// The scan is bounded: at most the last 64 bytes are examined, and a 0xFF byte
    /// that is followed by 0x00 is a stuffed byte (the byte stuffing of the entropy
    /// stream) and not a marker.
    /// </remarks>
    private static bool HasJpegEndMarker(byte[] bytes)
    {
        const int searchWindow = 64;

        var start = Math.Max(0, bytes.Length - searchWindow);
        for (var i = bytes.Length - 2; i >= start; i--)
        {
            if (bytes[i] != 0xFF)
            {
                continue;
            }

            // 0xFF 0x00 is a stuffed 0xFF inside the entropy stream, not a marker.
            if (bytes[i + 1] == 0x00)
            {
                continue;
            }

            if (bytes[i + 1] == 0xD9)
            {
                return true;
            }
        }

        return false;
    }
}
