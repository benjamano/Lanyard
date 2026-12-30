namespace Lanyard.Shared.Kiosk;

/// <summary>
/// How long the kiosk's offline player waits on a "when the video ends" scene: the same limits as
/// the server's (VideoEndWait), so a scene behaves the same with or without the server.
/// </summary>
public static class OfflineVideoEndWait
{
    /// <summary>Until the player reports the video's length; a file that never loads gives up then.</summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Slack on top of the video's length, for an end report that never arrives.</summary>
    public static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(30);

    /// <summary>For a video whose length the browser can't tell: the end report is all there is.</summary>
    public static readonly TimeSpan UnknownLengthTimeout = TimeSpan.FromHours(4);

    /// <summary>How long to wait for the end once the player has reported the length (-1 when it isn't known).</summary>
    public static TimeSpan AfterLoaded(double lengthSeconds) =>
        double.IsFinite(lengthSeconds) && lengthSeconds > 0
            ? TimeSpan.FromSeconds(Math.Min(lengthSeconds, UnknownLengthTimeout.TotalSeconds)) + EndGrace
            : UnknownLengthTimeout;
}
