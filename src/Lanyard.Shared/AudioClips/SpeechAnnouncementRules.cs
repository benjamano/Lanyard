namespace Lanyard.Shared.AudioClips;

/// <summary>Shared by the server and the kiosk for live (filled-in) announcements.</summary>
public static class SpeechAnnouncementRules
{
    // The first kiosk version that plays a live announcement from a temporary file and deletes it
    // after. Older kiosks are sent the announcement's fallback sentence instead.
    public const string MinimumLiveClientVersion = "1.0.51";
}
