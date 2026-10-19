using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DualDisplay.App;

/// <summary>
/// Builds the fixed BGRA image shown on the receivers for the black/logo screen: a solid black field with the
/// user's logo centred on it, at the capture resolution so the encoder (locked to that size) accepts it.
/// </summary>
public static class StaticFrame
{
    public static byte[] Build(int width, int height, string? logoPath)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            if (LoadLogo(logoPath) is { } logo)
            {
                // Fit the logo into the middle of the screen without stretching it.
                var scale = Math.Min(width * 0.5 / logo.PixelWidth, height * 0.5 / logo.PixelHeight);
                var w = logo.PixelWidth * scale;
                var h = logo.PixelHeight * scale;
                dc.DrawImage(logo, new Rect((width - w) / 2, (height - h) / 2, w, h));
            }
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);

        var stride = width * 4;
        var pixels = new byte[height * stride];
        target.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static BitmapImage? LoadLogo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            // Decode from the file's bytes rather than letting WPF resolve the path as a URI: that avoids failures
            // on paths with spaces, '#' or non-ASCII characters, and doesn't keep the file open.
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(File.ReadAllBytes(path));
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or UnauthorizedAccessException)
        {
            return null; // an unreadable image just means a plain black screen
        }
    }
}
