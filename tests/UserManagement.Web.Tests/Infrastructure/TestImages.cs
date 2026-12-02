using SkiaSharp;

namespace UserManagement.Web.Tests.Infrastructure;

/// <summary>
/// Helpers to produce real image files on disk so a browser can upload them
/// through a file input (Playwright requires a real path, not a byte array).
///
/// <para>
/// The tests used to generate the images with ImageSharp, but ImageSharp 3.2.0+ needs
/// a license key at build time, which broke the Release/Docker build. SkiaSharp is
/// MIT-licensed and encodes both formats, so the fixtures are produced here instead.
/// </para>
/// </summary>
internal static class TestImages
{
    /// <summary>Creates a solid-colour JPEG in memory.</summary>
    public static byte[] CreateJpeg(int width = 640, int height = 480,
        byte r = 200, byte g = 30, byte b = 30)
        => Encode(width, height, r, g, b, SKEncodedImageFormat.Jpeg, 80);

    /// <summary>Creates a solid-colour PNG in memory.</summary>
    public static byte[] CreatePng(int width = 640, int height = 480,
        byte r = 20, byte g = 120, byte b = 200)
        => Encode(width, height, r, g, b, SKEncodedImageFormat.Png, 100);

    /// <summary>Writes a valid JPEG (default 640x480) and returns the file path.</summary>
    public static string WriteJpeg(string directory, string name, int width = 640, int height = 480,
        byte r = 200, byte g = 30, byte b = 30)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, Encode(width, height, r, g, b, SKEncodedImageFormat.Jpeg, 80));
        return path;
    }

    /// <summary>Writes a valid PNG and returns the file path.</summary>
    public static string WritePng(string directory, string name, int width = 640, int height = 480)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, Encode(width, height, 20, 120, 200, SKEncodedImageFormat.Png, 100));
        return path;
    }

    /// <summary>
    /// Writes a file that is NOT a valid image (plain text with a .jpg extension)
    /// so the server-side image validation can be exercised.
    /// </summary>
    public static string WriteInvalidImage(string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, "This is not an image. Just plain text pretending to be a JPG.");
        return path;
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
