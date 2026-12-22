using Lanyard.Shared.Kiosk;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Lanyard.Client.ProjectionPrograms;

/// <summary>
/// Keeps full-screen shows in front of everything else on their screens while nobody is using the
/// PC. When to is <see cref="ShowInFrontRule"/>'s decision; this carries it out for every show
/// that's open. Dispatcher thread only, like the windows themselves.
/// </summary>
internal static class ShowFrontKeeper
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(1);

    private static readonly IntPtr AboveEverything = new(-1);
    private const uint KeepSizeAndPlace = 0x0001 | 0x0002;
    private const uint WithoutTakingFocus = 0x0010;

    // Oldest first, which is also back to front: where two overlap, the one opened later belongs
    // in front.
    private static readonly List<ProjectionWindow> _shows = [];
    private static DispatcherTimer? _timer;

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

            if (show.Topmost != keepInFront)
            {
                show.Topmost = keepInFront;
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
            IntPtr handle = new WindowInteropHelper(inFront[i]).Handle;

            if (handle != IntPtr.Zero && SetWindowPos(handle, behind, 0, 0, 0, 0, KeepSizeAndPlace | WithoutTakingFocus))
            {
                behind = handle;
            }
        }
    }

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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
