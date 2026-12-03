using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Phase7;

/// <summary>
/// The image pipeline of Phase 7 — the part that decides whether an uploaded file is
/// an image at all.
///
/// <para>
/// The pipeline is the FIRST line of defence against the untrusted input: it decides
/// the format from the magic bytes, measures the dimensions from the header and
/// decodes the file. A file that fails here never reaches the OCR engine and never
/// reaches the CDN.
/// </para>
///
/// <para>
/// The cases are the ones the plan names: the wrong format, the corrupt file, the
/// file that is too large, and the file whose header declares an absurd size (the
/// "decompression bomb").
/// </para>
/// </summary>
public class OcrImagePipelineTests
{
    private readonly ImageValidator _validator;

    public OcrImagePipelineTests()
    {
        _validator = new ImageValidator(
            Options.Create(new FileStorageOptions
            {
                RootPath = Path.GetTempPath(),
                MaxFileSizeBytes = 5_000_000,
                MaxPixelSize = 8000
            }),
            NullLogger<ImageValidator>.Instance);
    }

    // ---------- the accepted formats ----------

    [Fact]
    public async Task A_Jpeg_Is_Accepted_And_Its_Dimensions_Are_Read()
    {
        var bytes = TestImageFactory.CreateJpeg(320, 240);

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/jpeg", CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.ContentType.Should().Be("image/jpeg");
        result.Image!.Format.Should().Be("jpg");
        result.Image.Width.Should().Be(320);
        result.Image.Height.Should().Be(240);
    }

    [Fact]
    public async Task A_Png_Is_Accepted_And_Its_Dimensions_Are_Read()
    {
        var bytes = TestImageFactory.CreatePng(200, 150);

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/png", CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.ContentType.Should().Be("image/png");
        result.Image!.Format.Should().Be("png");
        result.Image.Width.Should().Be(200);
        result.Image.Height.Should().Be(150);
    }

    [Fact]
    public async Task The_Content_Type_Header_Is_Not_Trusted()
    {
        // A PNG that claims to be a JPEG: the magic bytes decide.
        var bytes = TestImageFactory.CreatePng(100, 100);

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/jpeg", CancellationToken.None);

        result.IsValid.Should().BeTrue();
        result.ContentType.Should().Be("image/png",
            "the server-side format comes from the bytes, not from the header.");
    }

    // ---------- the rejected formats ----------

    [Fact]
    public async Task A_Text_File_Is_Rejected()
    {
        var bytes = "this is definitely not an image"u8.ToArray();

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/png", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(415);
        result.Error.Should().Contain("JPG hoặc PNG");
    }

    [Fact]
    public async Task A_Pdf_Is_Rejected()
    {
        var bytes = "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n%%EOF\n"u8.ToArray();

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "application/pdf", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(415);
    }

    [Fact]
    public async Task A_Truncated_Jpeg_Is_Rejected()
    {
        // A JPEG whose header says 320x240 but whose pixel data was cut in half.
        var bytes = TestImageFactory.CreateJpeg(320, 240);
        var truncated = bytes.Take(bytes.Length / 2).ToArray();

        var result = await _validator.ValidateAsync(new MemoryStream(truncated), "image/jpeg", CancellationToken.None);

        result.IsValid.Should().BeFalse("a half-written file must not reach the OCR engine.");
        result.StatusCode.Should().Be(415);
    }

    [Fact]
    public async Task A_Truncated_Png_Is_Rejected()
    {
        // A PNG whose IDAT stream was cut short: SkiaSharp would decode the rows it
        // got, so the missing IEND chunk is what rejects the file.
        var bytes = TestImageFactory.CreatePng(320, 240);
        var truncated = bytes.Take(bytes.Length - 20).ToArray();

        var result = await _validator.ValidateAsync(new MemoryStream(truncated), "image/png", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(415);
    }

    [Fact]
    public async Task An_Empty_File_Is_Rejected()
    {
        var result = await _validator.ValidateAsync(new MemoryStream(Array.Empty<byte>()), "image/png", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(415);
    }

    [Fact]
    public async Task A_File_That_Is_Too_Large_Is_Rejected_With_413()
    {
        // A dedicated validator with a small limit, so the test does not depend on
        // how well the fixture compresses.
        var validator = new ImageValidator(
            Options.Create(new FileStorageOptions
            {
                RootPath = Path.GetTempPath(),
                MaxFileSizeBytes = 10_000,
                MaxPixelSize = 8000
            }),
            NullLogger<ImageValidator>.Instance);

        var bytes = TestImageFactory.CreateNoisyPng(500, 500);
        bytes.Length.Should().BeGreaterThan(10_000, "the fixture must exceed the limit.");
        var result = await validator.ValidateAsync(new MemoryStream(bytes), "image/png", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(413);
        result.Error.Should().Contain("dung lượng");
    }

    [Fact]
    public async Task An_Image_Whose_Header_Declares_An_Absurd_Size_Is_Rejected_Before_The_Decode()
    {
        // The "decompression bomb": a tiny file whose PNG header declares a gigantic
        // canvas. The validator reads the dimensions from the HEADER, so it rejects
        // the file without ever allocating the pixels.
        var bytes = BuildPngWithDeclaredDimensions(20_000, 20_000);

        // Sanity: the file is tiny.
        bytes.Length.Should().BeLessThan(200);

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/png", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.Error.Should().Contain("Kích thước");
    }

    [Fact]
    public async Task The_Stream_Is_Rewound_For_The_Caller()
    {
        var bytes = TestImageFactory.CreatePng(100, 100);
        var stream = new MemoryStream(bytes);

        await _validator.ValidateAsync(stream, "image/png", CancellationToken.None);

        stream.Position.Should().Be(0, "the caller must be able to read the stream itself.");
    }

    [Fact]
    public async Task A_File_That_Is_Not_An_Image_Is_Rejected_Even_When_The_Extension_Says_Jpeg()
    {
        // The extension is not consulted at all.
        var bytes = "PK\x03\x04zip-content"u8.ToArray();

        var result = await _validator.ValidateAsync(new MemoryStream(bytes), "image/jpeg", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.StatusCode.Should().Be(415);
    }

    /// <summary>
    /// Builds a PNG whose IHDR declares the given dimensions but whose payload is
    /// almost empty - the shape of a decompression bomb.
    /// </summary>
    private static byte[] BuildPngWithDeclaredDimensions(int width, int height)
    {
        // 8 bytes signature + IHDR chunk (4 length + 4 type + 13 payload + 4 CRC).
        var bytes = new byte[33];

        // The PNG signature.
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;

        // The IHDR length (13).
        bytes[8] = 0x00;
        bytes[9] = 0x00;
        bytes[10] = 0x00;
        bytes[11] = 0x0D;

        // The chunk type.
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';

        // The dimensions, big-endian.
        bytes[16] = (byte)(width >> 24);
        bytes[17] = (byte)(width >> 16);
        bytes[18] = (byte)(width >> 8);
        bytes[19] = (byte)width;
        bytes[20] = (byte)(height >> 24);
        bytes[21] = (byte)(height >> 16);
        bytes[22] = (byte)(height >> 8);
        bytes[23] = (byte)height;

        // The bit depth (8) and the colour type (6 = RGBA), then the rest of the
        // IHDR payload, and finally the CRC — the CRC value does not matter here
        // because the dimension probe runs before the decode.
        bytes[24] = 0x08;
        bytes[25] = 0x06;
        bytes[26] = 0x00;
        bytes[27] = 0x00;
        bytes[28] = 0x00;

        return bytes;
    }
}
