using System.Runtime.InteropServices;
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

// The signed-in user's Windows desktop. Only works on Windows, in a session with a real desktop.
internal static class Desktop
{
    private const int ScreenWidthMetric = 0;
    private const int ScreenHeightMetric = 1;
    private const uint CopyIncludingLayeredWindows = 0x00CC0020 | 0x40000000;
    private const uint CommandMessage = 0x0111;
    private const int MinimiseAllCommand = 419;
    private static readonly nint PerMonitorAwareV2 = -4;

    public static DesktopScreenshot TakeScreenshot()
    {
        // Without this, Windows tells the test host about a smaller screen when text is scaled up.
        nint previousAwareness = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        nint screen = 0;
        nint memory = 0;
        nint picture = 0;

        try
        {
            int width = GetSystemMetrics(ScreenWidthMetric);
            int height = GetSystemMetrics(ScreenHeightMetric);

            screen = GetDC(0);

            // Negative height: rows from the top down, as SkiaSharp keeps them.
            BitmapInfoHeader header = new()
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32
            };

            picture = CreateDIBSection(screen, ref header, 0, out nint pixels, 0, 0);

            if (screen == 0 || picture == 0)
            {
                throw new VirtualKioskException("Windows has no desktop to take a picture of. The virtual kiosk has to run in a signed-in session, not as a service.");
            }

            memory = CreateCompatibleDC(screen);
            nint previous = SelectObject(memory, picture);
            bool copied = BitBlt(memory, 0, 0, width, height, screen, 0, 0, CopyIncludingLayeredWindows);
            SelectObject(memory, previous);

            if (!copied)
            {
                throw new VirtualKioskException("Windows wouldn't let the test copy the screen. It may be locked.");
            }

            SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            int bytes = checked(width * height * 4);
            byte[] row = new byte[bytes];
            Marshal.Copy(pixels, row, 0, bytes);
            Marshal.Copy(row, 0, bitmap.GetPixels(), bytes);

            return new DesktopScreenshot(bitmap);
        }
        finally
        {
            if (memory != 0) DeleteDC(memory);
            if (picture != 0) DeleteObject(picture);
            if (screen != 0) ReleaseDC(0, screen);
            SetThreadDpiAwarenessContext(previousAwareness);
        }
    }

    // A venue PC has nothing else open. Only minimises, so a developer's windows are still there.
    public static void MinimiseEverything()
    {
        nint taskbar = FindWindow("Shell_TrayWnd", null);

        if (taskbar != 0)
        {
            PostMessage(taskbar, CommandMessage, MinimiseAllCommand, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ColoursUsed;
        public uint ColoursImportant;
    }

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint thing);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint operation);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint thing);
}
