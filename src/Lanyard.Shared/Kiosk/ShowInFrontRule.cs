namespace Lanyard.Shared.Kiosk;

/// <summary>
/// Whether a show should be kept in front of everything else on its screen right now.
/// </summary>
/// <remarks>
/// A show used to be an ordinary window, so anything could end up in front of it and stay there
/// with nobody at the venue to notice: another program's window, or the kiosk app's own log window
/// when the show happened to open behind it. A full-screen show is now kept in front, except
/// while somebody is using the PC, who has to be able to get at everything else on it.
/// </remarks>
public static class ShowInFrontRule
{
    /// <summary>How long after the last key press or mouse movement the PC still counts as in use.</summary>
    public static readonly TimeSpan InUseFor = TimeSpan.FromMinutes(2);

    /// <param name="isFullScreen">False for a show in a window of its own size, which is left wherever it's put.</param>
    /// <param name="sinceShowOpened">How long this show's window has been open.</param>
    /// <param name="sinceLastInput">How long since the keyboard or mouse was last used, or null when Windows can't say.</param>
    public static bool KeepInFront(bool isFullScreen, TimeSpan sinceShowOpened, TimeSpan? sinceLastInput)
    {
        if (!isFullScreen)
        {
            return false;
        }

        // A show nobody can see is worse than one that somebody has to move out of the way.
        if (sinceLastInput is not TimeSpan idle)
        {
            return true;
        }

        // Nobody has touched the PC since the show opened, so it isn't in anybody's way: the
        // kiosk started by itself, or whoever started it wanted the show.
        if (idle >= sinceShowOpened)
        {
            return true;
        }

        return idle >= InUseFor;
    }
}
