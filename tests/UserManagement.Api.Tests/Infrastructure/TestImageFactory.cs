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
