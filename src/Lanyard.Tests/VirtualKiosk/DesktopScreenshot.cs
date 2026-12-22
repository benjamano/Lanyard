using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A picture of the whole main screen as a person in front of it would see it - taskbar, message
// boxes and all - rather than of one window. The kiosk's own remote screenshot can't tell whether
// something was covering the show, which is what a venue rings up about.
internal sealed class DesktopScreenshot : IDisposable
{
    // Browsers and drivers round colours slightly differently.
    private const int ColourTolerance = 8;

    private readonly SKBitmap _bitmap;

    public DesktopScreenshot(SKBitmap bitmap)
    {
        _bitmap = bitmap;
    }

    public int Width => _bitmap.Width;
    public int Height => _bitmap.Height;

    public SKColor At(int x, int y) => _bitmap.GetPixel(x, y);

    // Whether the screen's outermost pixels are all this colour, right round. A show that fills the
    // screen passes; a taskbar, a window border, a scroll bar or a gap at one edge doesn't.
    public bool IsEdgedWith(SKColor colour) => FirstEdgeThatIsNot(colour) is null;

    public string? FirstEdgeThatIsNot(SKColor colour)
    {
        const int steps = 64;

        for (int step = 0; step <= steps; step++)
        {
            int x = (Width - 1) * step / steps;
            int y = (Height - 1) * step / steps;

            foreach ((string edge, int px, int py) in new[] { ("top", x, 0), ("bottom", x, Height - 1), ("left", 0, y), ("right", Width - 1, y) })
            {
                SKColor actual = At(px, py);

                if (!IsClose(actual, colour))
                {
                    return $"the {edge} edge is {Describe(actual)} at {px},{py}, not {Describe(colour)}";
                }
            }
        }

        return null;
    }

    // How much of the screen is this colour, from 0 to 1. Samples every fourth pixel each way.
    public double ShareOf(SKColor colour)
    {
        int matching = 0;
        int looked = 0;

        for (int y = 0; y < Height; y += 4)
        {
            for (int x = 0; x < Width; x += 4)
            {
                looked++;

                if (IsClose(At(x, y), colour))
                {
                    matching++;
                }
            }
        }

        return (double)matching / looked;
    }

    public void SavePng(string path)
    {
        using SKData data = _bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Save(data, path);
    }

    // A small copy for the pull request, where a full-size PNG for every run would soon add up.
    public void SaveSmallCopy(string path, int width = 960)
    {
        int height = Math.Max(1, Height * width / Width);
        using SKBitmap small = _bitmap.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKCubicResampler.Mitchell));
        using SKData data = small.Encode(SKEncodedImageFormat.Webp, 80);
        Save(data, path);
    }

    public void Dispose() => _bitmap.Dispose();

    public static string Describe(SKColor colour) => $"#{colour.Red:X2}{colour.Green:X2}{colour.Blue:X2}";

    private static bool IsClose(SKColor a, SKColor b) =>
        Math.Abs(a.Red - b.Red) <= ColourTolerance
        && Math.Abs(a.Green - b.Green) <= ColourTolerance
        && Math.Abs(a.Blue - b.Blue) <= ColourTolerance;

    private static void Save(SKData data, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream file = File.Create(path);
        data.SaveTo(file);
    }
}
