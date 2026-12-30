using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A window some program has open: what it says if it's a message box, or else its title.
internal sealed record OpenWindow(nint Handle, string Words, string Program)
{
    public override string ToString() => $"\"{Words}\" ({Program})";
}

// The signed-in user's Windows desktop. Only works on Windows, in a session with a real desktop.
internal static class Desktop
{
    private const int ScreenWidthMetric = 0;
    private const int ScreenHeightMetric = 1;
    private const uint CopyIncludingLayeredWindows = 0x00CC0020 | 0x40000000;
    private const uint CommandMessage = 0x0111;
    private const int MinimiseAllCommand = 419;
    private const uint GetTextMessage = 0x000D;
    private const uint CloseMessage = 0x0010;
    private const string MessageBoxClass = "#32770";
    private const int MessageBoxTextId = 0xFFFF;
    private const string TaskbarClass = "Shell_TrayWnd";
    private const uint WholeWindow = 2;
    private const uint KeepSizeAndPlace = 0x0001 | 0x0002;
    private const uint WithoutTheKeyboard = 0x0010;
    private const nint AboveEverything = -1;
    private const int ExtendedStyle = -20;
    private const int AlwaysOnTopStyle = 0x0008;
    private const uint MouseMoved = 0x0001;
    private const uint LeftButtonDown = 0x0002;
    private const uint LeftButtonUp = 0x0004;
    private static readonly nint PerMonitorAwareV2 = -4;

    // How far apart to look, in pixels: no window worth worrying about fits in between.
    private const int LookEvery = 40;

    public static DesktopScreenshot TakeScreenshot() => InRealPixels(() =>
    {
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
        }
    });

    // Null if all there is to see is one window of this program's, filling the screen, or else what's
    // in front of it. A message box in the middle of a show leaves its edges just as they should be.
    public static OpenWindow? InFrontOf(string processName) => InRealPixels(() =>
    {
        HashSet<uint> processes = IdsOf(processName);
        int width = GetSystemMetrics(ScreenWidthMetric);
        int height = GetSystemMetrics(ScreenHeightMetric);

        for (int y = LookEvery / 2; y < height; y += LookEvery)
        {
            for (int x = LookEvery / 2; x < width; x += LookEvery)
            {
                // The point is usually in some part of a window: a button, or the browser in the kiosk's.
                nint window = GetAncestor(WindowFromPoint(new ScreenPoint { X = x, Y = y }), WholeWindow);
                GetWindowThreadProcessId(window, out uint process);
                GetWindowRect(window, out ScreenArea area);

                bool fillsTheScreen = area.Left <= 0 && area.Top <= 0 && area.Right >= width && area.Bottom >= height;

                if (!processes.Contains(process) || !fillsTheScreen)
                {
                    return new OpenWindow(window, WordsOn(window), NameOf(process));
                }
            }
        }

        return (OpenWindow?)null;
    });

    // A venue PC has nothing else open. Only minimises, so a developer's windows are still there.
    public static void MinimiseEverything()
    {
        nint taskbar = FindWindow(TaskbarClass, null);

        if (taskbar != 0)
        {
            PostMessage(taskbar, CommandMessage, MinimiseAllCommand, 0);
        }
    }

    // Every message box a program has open, in front of the show or behind it. Even one nobody can see
    // holds up whatever opened it until somebody presses OK.
    public static IReadOnlyList<OpenWindow> MessageBoxesOf(string processName)
    {
        HashSet<uint> processes = IdsOf(processName);
        List<OpenWindow> boxes = [];

        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint process);

            if (processes.Contains(process) && IsWindowVisible(window) && ClassOf(window) == MessageBoxClass)
            {
                boxes.Add(new OpenWindow(window, WordsOn(window), processName));
            }

            return true;
        }, 0);

        return boxes;
    }

    public static void Close(OpenWindow window) => PostMessage(window.Handle, CloseMessage, 0, 0);

    // The first window anybody can see with these words in its title, or 0. A program's log window is
    // titled with the program's path.
    public static nint WindowTitled(string words)
    {
        nint found = 0;

        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window) && TextOf(window).Contains(words, StringComparison.OrdinalIgnoreCase))
            {
                found = window;
            }

            return found == 0;
        }, 0);

        return found;
    }

    // To the top of the pile of ordinary windows, without moving it, sizing it or giving it the
    // keyboard. Measured on GitHub's machines: this works for the kiosk app's own log window, which
    // is the active window while a kiosk runs, and does nothing for a window of some other program
    // that nobody is using. PutAboveEverything is for those.
    public static void PutOnTop(nint window) => SetWindowPos(window, 0, 0, 0, 0, 0, KeepSizeAndPlace | WithoutTheKeyboard);

    // Always-on-top, and in front of the other always-on-top windows: as far forward as any
    // program can put a window of its own, with nobody at the PC to click on it.
    public static void PutAboveEverything(nint window) => SetWindowPos(window, AboveEverything, 0, 0, 0, 0, KeepSizeAndPlace | WithoutTheKeyboard);

    public static bool IsAlwaysOnTop(nint window) => (GetWindowLong(window, ExtendedStyle) & AlwaysOnTopStyle) != 0;

    // True when nearly all of a window can be seen, with nothing in front of it.
    public static bool CanBeSeen(nint window) => InRealPixels(() =>
    {
        const int across = 6;

        if (!IsWindowVisible(window) || !GetWindowRect(window, out ScreenArea area) || area.Right <= area.Left || area.Bottom <= area.Top)
        {
            return false;
        }

        int seen = 0;

        for (int row = 0; row < across; row++)
        {
            for (int column = 0; column < across; column++)
            {
                ScreenPoint point = new()
                {
                    X = area.Left + (area.Right - area.Left) * (2 * column + 1) / (2 * across),
                    Y = area.Top + (area.Bottom - area.Top) * (2 * row + 1) / (2 * across)
                };

                if (GetAncestor(WindowFromPoint(point), WholeWindow) == window)
                {
                    seen++;
                }
            }
        }

        return seen >= across * across * 9 / 10;
    });

    // A nudge of the mouse and back, which is all it takes for Windows to count the PC as in use.
    public static void MoveTheMouse()
    {
        Input[] nudges = [Nudge(1), Nudge(-1)];

        if (SendInput((uint)nudges.Length, nudges, Marshal.SizeOf<Input>()) != nudges.Length)
        {
            throw new VirtualKioskException("Windows wouldn't take a mouse movement from the test, so it couldn't act as somebody using the PC.");
        }
    }

    // Somebody pressing the left button on whatever is at this place on the screen.
    public static void Click(int x, int y)
    {
        bool moved = InRealPixels(() => SetCursorPos(x, y));
        Input[] press = [Press(LeftButtonDown), Press(LeftButtonUp)];

        if (!moved || SendInput((uint)press.Length, press, Marshal.SizeOf<Input>()) != press.Length)
        {
            throw new VirtualKioskException("Windows wouldn't take a click from the test, so it couldn't act as somebody using the PC.");
        }
    }

    // How long since anybody used this PC's keyboard or mouse.
    public static TimeSpan SinceLastUsed()
    {
        LastInput last = new() { Size = (uint)Marshal.SizeOf<LastInput>() };

        // Both count milliseconds since Windows started, and wrap round together.
        return GetLastInputInfo(ref last) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - last.Time)) : TimeSpan.MaxValue;
    }

    private static Input Nudge(int right) => new() { Type = 0, Mouse = new MouseInput { X = right, Flags = MouseMoved } };

    private static Input Press(uint button) => new() { Type = 0, Mouse = new MouseInput { Flags = button } };

    // Without this, Windows tells the test host about a smaller screen when text is scaled up.
    private static T InRealPixels<T>(Func<T> look)
    {
        nint previousAwareness = SetThreadDpiAwarenessContext(PerMonitorAwareV2);

        try
        {
            return look();
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousAwareness);
        }
    }

    private static HashSet<uint> IdsOf(string processName) => [.. Process.GetProcessesByName(processName).Select(x => (uint)x.Id)];

    private static string NameOf(uint process)
    {
        try
        {
            return Process.GetProcessById((int)process).ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return "a program that has closed since";
        }
    }

    private static string WordsOn(nint window)
    {
        string kind = ClassOf(window);

        if (kind == TaskbarClass)
        {
            return "the taskbar";
        }

        string words = kind == MessageBoxClass ? TextOf(GetDlgItem(window, MessageBoxTextId)) : string.Empty;
        return words.Length > 0 ? words : TextOf(window);
    }

    private static string ClassOf(nint window)
    {
        char[] name = new char[256];
        return new string(name, 0, GetClassName(window, name, name.Length));
    }

    private static string TextOf(nint window)
    {
        char[] text = new char[1024];
        SendMessageTimeout(window, GetTextMessage, text.Length, text, 0, 1000, out nint length);
        return new string(text, 0, (int)length).ReplaceLineEndings(" ").Trim();
    }

    private delegate bool WindowVisitor(nint window, nint parameter);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenArea
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    // INPUT, with only the mouse's part of it: the biggest, so the size is right for all three.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput last);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowVisitor visitor, nint parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint which);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out ScreenArea area);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] name, int length);

    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint length, [Out] char[] text, uint flags, uint milliseconds, out nint result);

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
