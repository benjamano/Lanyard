using SkiaSharp;
using ZXing;
using ZXing.Common;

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

    // Null if this is what a scene with this background should look like, or else what's wrong with it.
    // The right edges aren't enough: a broken page can have nothing inside them, or the wrong thing, or
    // words nobody could read. (They're tiny until showPlayer.js has loaded and fitted them. After that,
    // a test scene's fill nearly a fifth of the screen, and the pairing code's box fills a thirteenth.)
    public string? WrongWith(SKColor background)
    {
        double share = ShareOf(background);

        return FirstEdgeThatIsNot(background)
            ?? (share < 0.6 ? $"only {share * 100:0}% of it is {Describe(background)}" : null)
            ?? (share > 0.98 ? "its words are missing or tiny" : null);
    }

    // Null if the screen's outermost pixels are all this colour, right round, or else what isn't. A
    // show that fills the screen passes; a taskbar, a window border, a scroll bar or a gap at one
    // edge doesn't.
    private string? FirstEdgeThatIsNot(SKColor colour)
    {
        const int steps = 64;

        for (int step = 0; step <= steps; step++)
        {
            int x = (Width - 1) * step / steps;
            int y = (Height - 1) * step / steps;

            foreach ((string edge, int px, int py) in new[] { ("top", x, 0), ("bottom", x, Height - 1), ("left", 0, y), ("right", Width - 1, y) })
            {
                SKColor actual = _bitmap.GetPixel(px, py);

                if (!IsClose(actual, colour))
                {
                    return $"the {edge} edge is {Describe(actual)} at {px},{py}, not {Describe(colour)}";
                }
            }
        }

        return null;
    }

    // How much of the screen is this colour, from 0 to 1. Samples every fourth pixel each way.
    public double ShareOf(SKColor colour) => ShareOf(colour, new SKRectI(0, 0, Width, Height));

    // The same, for one part of the screen.
    public double ShareOf(SKColor colour, SKRectI area)
    {
        int matching = 0;
        int looked = 0;

        for (int y = area.Top; y < area.Bottom; y += 4)
        {
            for (int x = area.Left; x < area.Right; x += 4)
            {
                looked++;

                if (IsClose(_bitmap.GetPixel(x, y), colour))
                {
                    matching++;
                }
            }
        }

        return (double)matching / looked;
    }

    // How much of this picture isn't the same as another one, from 0 to 1. Looks at every pixel, as a
    // changed word on a big screen is a very small part of it.
    public double ShareDifferentFrom(DesktopScreenshot other)
    {
        if (Width != other.Width || Height != other.Height)
        {
            return 1;
        }

        int different = 0;

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                if (!IsClose(_bitmap.GetPixel(x, y), other._bitmap.GetPixel(x, y)))
                {
                    different++;
                }
            }
        }

        return (double)different / (Width * Height);
    }

    // What a phone's camera would read from a QR code on the screen, or null if it couldn't.
    public string? ReadQrCode()
    {
        byte[] pixels = new byte[Width * Height * 4];

        for (int y = 0, i = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++, i += 4)
            {
                SKColor pixel = _bitmap.GetPixel(x, y);
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (pixel.Red, pixel.Green, pixel.Blue, 255);
            }
        }

        BarcodeReaderGeneric reader = new() { Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] } };

        return reader.Decode(new RGBLuminanceSource(pixels, Width, Height, RGBLuminanceSource.BitmapFormat.RGBA32))?.Text;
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
