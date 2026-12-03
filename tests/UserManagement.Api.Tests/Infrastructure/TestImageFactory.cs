using SkiaSharp;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// Produces real JPEG/PNG bytes for the tests.
///
/// <para>
/// The tests used to generate the images with ImageSharp, but ImageSharp 3.2.0+ needs
/// a license key at build time, which broke the Release/Docker build. SkiaSharp is
/// MIT-licensed and encodes both formats, so the fixtures are produced here instead.
/// </para>
/// </summary>
internal static class TestImageFactory
{
    /// <summary>Creates a solid-colour JPEG of the given size.</summary>
    public static byte[] CreateJpeg(int width = 640, int height = 480,
        byte r = 200, byte g = 30, byte b = 30)
        => Encode(width, height, r, g, b, SKEncodedImageFormat.Jpeg, 80);

    /// <summary>Creates a solid-colour PNG of the given size.</summary>
    public static byte[] CreatePng(int width = 640, int height = 480,
        byte r = 20, byte g = 120, byte b = 200)
        => Encode(width, height, r, g, b, SKEncodedImageFormat.Png, 100);

    /// <summary>
    /// Creates a PNG whose pixels are random noise, so it does NOT compress well.
    /// </summary>
    /// <remarks>
    /// A solid-colour image compresses to almost nothing, so a test that needs a file
    /// above a size limit cannot use one. The noise makes the encoded size close to
    /// the raw size, which is what such a test needs.
    /// </remarks>
    public static byte[] CreateNoisyPng(int width = 500, int height = 500)
    {
        var random = new Random(1234);

        using var bitmap = new SKBitmap(new SKImageInfo(
            width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));

        // The pixels are painted one by one through the safe bitmap API, so the test
        // project does not need the unsafe flag.
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, new SKColor(
                    (byte)random.Next(256),
                    (byte)random.Next(256),
                    (byte)random.Next(256),
                    (byte)255));
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Encode(int width, int height, byte r, byte g, byte b,
        SKEncodedImageFormat format, int quality)
    {
        using var surface = SKSurface.Create(new SKImageInfo(
            width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));

        surface.Canvas.Clear(new SKColor(r, g, b));
        using var image = surface.Snapshot();
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }
}
