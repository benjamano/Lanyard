using Lanyard.Shared.Enum;

namespace Lanyard.Shared.DTO;

/// <summary>
/// Tells a kiosk to play an audio clip over its music. The kiosk ducks the music itself, so the
/// server's idea of the kiosk's volume (and the music schedule's) never changes.
/// </summary>
public class AudioClipPlayCommand
{
    // Identifies this one play on this one kiosk; the kiosk's reports carry it back.
    public Guid PlayId { get; set; }
    public Guid ClipId { get; set; }

    // Changes whenever the clip's audio is replaced, so a kiosk never plays a stale cached copy.
    public string ContentVersion { get; set; } = string.Empty;

    // One of AudioClipFormats.Extensions, e.g. ".mp3".
    public string FileExtension { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }

    // 0-100: how loud the clip itself plays.
    public int Volume { get; set; } = 100;

    // 0-100: the music's level while the clip plays, as a share of its normal level.
    public int DuckToPercent { get; set; }
    public int FadeDownMs { get; set; }
    public int FadeUpMs { get; set; }

    // A live announcement made for this play only ("{party.child-name}'s party..."): it can name
    // someone, so the kiosk plays it from a temporary file it deletes afterwards, never the clip
    // cache. StreamPath is where to fetch it, under /api. Kiosks before
    // SpeechAnnouncementRules.MinimumLiveClientVersion ignore both, so the server never sends
    // them one.
    public bool DoNotCache { get; set; }
    public string? StreamPath { get; set; }

    // The clip's stored audio (its fallback sentence), played instead if the live one can't be
    // fetched: a server restart or a dropped connection shouldn't leave the venue in silence.
    public string? FallbackContentVersion { get; set; }
    public string? FallbackFileExtension { get; set; }
}

public class AudioClipPlaybackReport
{
    public Guid PlayId { get; set; }
    public AudioClipPlaybackStatus Status { get; set; }
    public string? Error { get; set; }
}
