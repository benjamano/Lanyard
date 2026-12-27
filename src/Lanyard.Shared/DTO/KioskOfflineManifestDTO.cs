using System.Text.Json.Serialization;

namespace Lanyard.Shared.DTO;

/// <summary>
/// Everything a kiosk needs to keep its screens playing from disk while it can't reach the
/// server: each display's ambient program, already reduced to the steps that can play offline
/// (Show Text, Play a Video, Delay), plus this kiosk's offline settings.
/// </summary>
public class KioskOfflineManifestDTO
{
    /// <summary>
    /// A hash of the content below. Changes whenever anything a kiosk would play or download
    /// changes, so the kiosk only re-syncs when it has to.
    /// </summary>
    public string ManifestVersion { get; set; } = string.Empty;

    public DateTime GeneratedUtc { get; set; }

    public bool OfflineFallbackEnabled { get; set; }
    public int OfflineAfterSeconds { get; set; }
    public int CacheLimitMb { get; set; }

    public List<KioskOfflineDisplayDTO> Displays { get; set; } = [];

    /// <summary>
    /// Screens staff sign in on, each with a "Can't reach Lanyard" scene in place of its show. Only
    /// opened when the screen's own page, which covers itself, isn't there to do it. Kiosks before
    /// 1.0.56 don't know this field.
    /// </summary>
    public List<KioskOfflineDisplayDTO> SignInScreens { get; set; } = [];

    /// <summary>Whether there is anything to go offline for.</summary>
    [JsonIgnore]
    public bool HasScreens => Displays.Count > 0 || SignInScreens.Count > 0;

    /// <summary>
    /// <see cref="KioskOfflineFormats.Scenes"/> when each display's <c>Scenes</c> and this
    /// <see cref="Media"/> list are filled in; 0 from a server older than shows. Kiosks before
    /// 1.0.52 don't know these fields and play <c>Steps</c>, which are still sent alongside.
    /// </summary>
    public int Format { get; set; }

    /// <summary>
    /// Every file the scenes use (videos, pictures, slideshows), once each, in screen then scene
    /// order: when the cache limit runs out it's the later ones that miss out.
    /// </summary>
    public List<KioskOfflineMediaDTO> Media { get; set; } = [];
}

public static class KioskOfflineFormats
{
    /// <summary>Text, video and Delay steps only.</summary>
    public const int Steps = 1;

    /// <summary>Whole scenes: layouts, pictures, clocks, countdowns, QR codes and transitions.</summary>
    public const int Scenes = 2;

    /// <summary>The kiosk release that first plays <see cref="Scenes"/>; older kiosks play the steps.</summary>
    public const string MinimumClientVersion = "1.0.52";
}

public class KioskOfflineMediaDTO
{
    public Guid FileId { get; set; }
    public long SizeBytes { get; set; }

    /// <summary>The name it's cached under, such as 3f2a….mp4. The extension tells the player's browser what it is.</summary>
    public string FileName { get; set; } = string.Empty;
}

public class KioskOfflineDisplayDTO
{
    public int DisplayIndex { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsFullScreen { get; set; } = true;
    public bool IsBorderless { get; set; } = true;
    public bool IsDarkTheme { get; set; }

    public bool RepeatInfinitely { get; set; } = true;
    public int RepeatNumberOfTimes { get; set; }

    public Guid ProgramId { get; set; }
    public string ProgramName { get; set; } = string.Empty;

    /// <summary>Steps the server left out because they need it live (Dashboard, Live Capture).</summary>
    public int SkippedStepCount { get; set; }

    public List<KioskOfflineStepDTO> Steps { get; set; } = [];

    /// <summary>
    /// The same show as whole scenes, for the scene player (manifest format 2). Scenes that need
    /// the server (a game to wait for, "show only when…" conditions) are left out, as are
    /// dashboards and cameras within a scene; live data shows each token's fallback.
    /// </summary>
    public List<KioskOfflineSceneDTO> Scenes { get; set; } = [];
}

/// <summary>A scene ready to draw: tokens already swapped for their fallbacks, QR codes already drawn.</summary>
public class KioskOfflineSceneDTO
{
    public Guid SceneId { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>The player's layout name: full, split, lower-third, l-shape, pip or grid.</summary>
    public string Layout { get; set; } = "full";

    public int DurationMilliseconds { get; set; }

    /// <summary>cut, fade, slide or zoom.</summary>
    public string Transition { get; set; } = "cut";
    public int TransitionMilliseconds { get; set; }

    /// <summary>
    /// Shows exactly what the scene before it showed (an old Delay or Wait for Game step): nothing
    /// changes on screen, it just stays for this scene's time.
    /// </summary>
    public bool Hold { get; set; }

    /// <summary>Carries on the scene before's background video rather than starting it again.</summary>
    public bool ContinueBackground { get; set; }

    /// <summary>Moves on when its video ends (the one marked ReportsEnd), not after its time.</summary>
    public bool UntilVideoEnds { get; set; }

    public bool HasBackground { get; set; }

    /// <summary>A #rrggbb colour, or null.</summary>
    public string? BackgroundColour { get; set; }
    public Guid? BackgroundImageId { get; set; }
    public Guid? BackgroundVideoId { get; set; }

    /// <summary>0-100.</summary>
    public int BackgroundVolume { get; set; }
    public bool BackgroundLoop { get; set; }
    public bool BackgroundReportsEnd { get; set; }

    public List<KioskOfflineLayerDTO> Layers { get; set; } = [];
}

public class KioskOfflineLayerDTO
{
    public int Slot { get; set; }

    /// <summary>text, title, image, video, clock, countdown, qr or slideshow.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The text, a title's main line, or a clock, countdown or QR code's label or caption.</summary>
    public string? Text { get; set; }
    public string? Subtitle { get; set; }

    /// <summary>auto, small, medium, large or huge.</summary>
    public string Size { get; set; } = "auto";

    /// <summary>left, centre or right.</summary>
    public string Align { get; set; } = "centre";

    /// <summary>A #rrggbb colour, or null for the page's.</summary>
    public string? Colour { get; set; }

    /// <summary>A picture or video, or a slideshow's pictures in order.</summary>
    public List<Guid> FileIds { get; set; } = [];

    /// <summary>cover or contain.</summary>
    public string Fit { get; set; } = "cover";

    /// <summary>0-100.</summary>
    public int Volume { get; set; }
    public bool Loop { get; set; }
    public bool ReportsEnd { get; set; }

    /// <summary>time, seconds or date.</summary>
    public string? ClockFormat { get; set; }

    /// <summary>A countdown's target as HH:mm, venue time.</summary>
    public string? CountdownTarget { get; set; }
    public string? DoneText { get; set; }

    /// <summary>A QR code as a PNG data: URI.</summary>
    public string? Image { get; set; }

    public int SecondsEach { get; set; }
}

public class KioskOfflineStepDTO
{
    public Guid StepId { get; set; }
    public int SortOrder { get; set; }

    /// <summary>One of ProjectionTemplateNames.ShowText, PlayVideo or Delay.</summary>
    public string TemplateName { get; set; } = string.Empty;

    public int HoldForMilliseconds { get; set; }

    public string? Text { get; set; }

    public Guid? VideoFileId { get; set; }
    public long? VideoSizeBytes { get; set; }
    public bool VideoShouldRepeat { get; set; }

    /// <summary>0-100, as the admin entered it.</summary>
    public int VideoVolume { get; set; } = 100;
}
