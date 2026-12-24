using Lanyard.Shared.Kiosk;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Lanyard.Client.ProjectionPrograms;

/// <summary>
/// Keeps full-screen shows in front of everything else on their screens while nobody is using the
/// PC, the way a screen saver would: when somebody touches the mouse or keyboard, each show goes
/// back behind the windows that were in front of it. When to be in front is
/// <see cref="ShowInFrontRule"/>'s decision; this carries it out for every show that's open.
/// Dispatcher thread only, like the windows themselves.
/// </summary>
internal static class ShowFrontKeeper
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    private static readonly IntPtr AboveEverything = new(-1);
    private const uint KeepSizeAndPlace = 0x0001 | 0x0002;
    private const uint WithoutTakingFocus = 0x0010;
    private const uint TheWindowInFront = 3;
    private const uint TheOwner = 4;
    private const int ExtendedStyle = -20;
    private const int AlwaysOnTopStyle = 0x00000008;
    private const int CloakedAttribute = 14;
    private const int MostWindowsToLookAt = 500;

    // Oldest first, which is also back to front: where two overlap, the one opened later belongs
    // in front.
    private static readonly List<ProjectionWindow> _shows = [];

    // The windows somebody could see in front of a show when it last came forward, nearest first.
    // They are what that person left open, and the show goes back behind them when the PC is next
    // used. A show with nothing in front of it has an empty list, and stays where it is.
    private static readonly Dictionary<ProjectionWindow, List<WindowInFront>> _cameForwardPast = [];

    private static DispatcherTimer? _timer;

    // The thread is kept too, because Windows reuses a closed window's handle for a new one.
    private readonly record struct WindowInFront(IntPtr Handle, uint Thread);

    public static void Add(ProjectionWindow show)
    {
        _shows.Add(show);

        _timer ??= new DispatcherTimer(CheckEvery, DispatcherPriority.Background, (_, _) => Check(), show.Dispatcher);
        _timer.Start();

        Check();
    }

    public static void Remove(ProjectionWindow show)
    {
        _shows.Remove(show);
        _cameForwardPast.Remove(show);

        if (_shows.Count == 0)
        {
            _timer?.Stop();
        }
    }

    private static void Check()
    {
        TimeSpan? sinceLastInput = SinceLastInput();
        List<ProjectionWindow> inFront = [];

        foreach (ProjectionWindow show in _shows)
        {
            bool keepInFront = ShowInFrontRule.KeepInFront(show.IsFullScreen, show.OpenFor, sinceLastInput);

            if (keepInFront && !show.Topmost)
            {
                ComeForward(show);
            }
            else if (!keepInFront && show.Topmost)
            {
                StepBack(show);
            }

            if (keepInFront)
            {
                inFront.Add(show);
            }
        }

        // The app's other always-on-top windows (the "which screen is this" overlay) belong in
        // front of a show, and are only up for a few seconds.
        if (inFront.Count == 0 || AnotherWindowOfOursIsOnTop())
        {
            return;
        }

        // Always-on-top alone doesn't hold the front: the taskbar is always-on-top too, and comes
        // back over a show whenever some other program's window becomes the active one. So the
        // shows are put back above everything each time, newest first with each older one
        // straight behind it, which never puts an older show in front of a newer one.
        IntPtr behind = AboveEverything;

        for (int i = inFront.Count - 1; i >= 0; i--)
        {
            IntPtr handle = HandleOf(inFront[i]);

            if (handle != IntPtr.Zero && SetWindowPos(handle, behind, 0, 0, 0, 0, KeepSizeAndPlace | WithoutTakingFocus))
            {
                behind = handle;
            }
        }
    }

    private static void ComeForward(ProjectionWindow show)
    {
        _cameForwardPast[show] = WindowsInFrontOf(HandleOf(show));
        show.Topmost = true;
    }

    private static void StepBack(ProjectionWindow show)
    {
        // Windows leaves a window that stops being always-on-top in front of every ordinary
        // window, which would hide whatever was in front of the show before it came forward.
        show.Topmost = false;

        if (!_cameForwardPast.Remove(show, out List<WindowInFront>? wasInFront))
        {
            return;
        }

        IntPtr handle = HandleOf(show);

        foreach (WindowInFront window in wasInFront)
        {
            bool stillThere = IsWindow(window.Handle) && GetWindowThreadProcessId(window.Handle, out _) == window.Thread;

            if (stillThere && !IsAlwaysOnTop(window.Handle))
            {
                // Straight behind the nearest of them, which is where the show was.
                SetWindowPos(handle, window.Handle, 0, 0, 0, 0, KeepSizeAndPlace | WithoutTakingFocus);
                return;
            }
        }
    }

    private static List<WindowInFront> WindowsInFrontOf(IntPtr show)
    {
        List<WindowInFront> inFront = [];

        if (show == IntPtr.Zero || !GetWindowRect(show, out Area showArea))
        {
            return inFront;
        }

        IntPtr window = show;

        for (int looked = 0; looked < MostWindowsToLookAt; looked++)
        {
            window = GetWindow(window, TheWindowInFront);

            // From the first always-on-top window forward they all are, and those stay in front
            // of a show by themselves once it stops being always-on-top.
            if (window == IntPtr.Zero || IsAlwaysOnTop(window))
            {
                break;
            }

            if (CanBeSeenOver(window, showArea) && !BelongsTo(window, show))
            {
                inFront.Add(new WindowInFront(window, GetWindowThreadProcessId(window, out _)));
            }
        }

        return inFront;
    }

    // Windows keeps plenty of windows nobody can see, and going back behind one of those could
    // leave the show behind something that was never in front of it.
    private static bool CanBeSeenOver(IntPtr window, Area showArea) =>
        IsWindowVisible(window)
        && !IsIconic(window)
        && !IsCloaked(window)
        && GetWindowRect(window, out Area area)
        && area.Left < showArea.Right && showArea.Left < area.Right
        && area.Top < showArea.Bottom && showArea.Top < area.Bottom;

    // A show's own pop-ups, such as a menu, move with it, so they don't say where it was.
    private static bool BelongsTo(IntPtr window, IntPtr show)
    {
        for (int levels = 0; levels < 8 && window != IntPtr.Zero; levels++)
        {
            window = GetWindow(window, TheOwner);

            if (window == show)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAlwaysOnTop(IntPtr window) => (GetWindowLong(window, ExtendedStyle) & AlwaysOnTopStyle) != 0;

    // Hidden by Windows itself, as a suspended Store app's window is, though it counts as visible.
    private static bool IsCloaked(IntPtr window) => DwmGetWindowAttribute(window, CloakedAttribute, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static IntPtr HandleOf(ProjectionWindow show) => new WindowInteropHelper(show).Handle;

    private static bool AnotherWindowOfOursIsOnTop() =>
        System.Windows.Application.Current.Windows.OfType<Window>().Any(x => x is not ProjectionWindow && x.IsVisible && x.Topmost);

    private static TimeSpan? SinceLastInput()
    {
        LastInputInfo info = new() { Size = (uint)Marshal.SizeOf<LastInputInfo>() };

        if (!GetLastInputInfo(ref info))
        {
            return null;
        }

        // Both count milliseconds since Windows started, and wrap round together.
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Area
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint which);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Area area);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
