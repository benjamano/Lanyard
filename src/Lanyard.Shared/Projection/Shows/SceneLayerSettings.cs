using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lanyard.Shared.Projection.Shows;

// Each layer kind's settings, stored as JSON on the layer row so a new kind or field needs no
// migration. Text may hold {tokens} (see ShowTokens). Shared with the kiosk's offline player.

public sealed record TextLayerSettings
{
    public string Text { get; init; } = string.Empty;
    public SceneTextSize Size { get; init; } = SceneTextSize.Auto;
    public SceneTextAlign Align { get; init; } = SceneTextAlign.Centre;

    /// <summary>A CSS hex colour such as #ffffff, or null for the theme's text colour.</summary>
    public string? Colour { get; init; }
}

public sealed record TitleLayerSettings
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public SceneTextAlign Align { get; init; } = SceneTextAlign.Centre;
    public string? Colour { get; init; }
}

public sealed record ImageLayerSettings
{
    public Guid? FileId { get; init; }
    public SceneImageFit Fit { get; init; } = SceneImageFit.Cover;
}

public sealed record VideoLayerSettings
{
    public Guid? FileId { get; init; }

    /// <summary>0 to 100.</summary>
    public int Volume { get; init; } = 100;
    public bool Loop { get; init; } = true;
    public SceneImageFit Fit { get; init; } = SceneImageFit.Cover;
}

public sealed record DashboardLayerSettings
{
    public Guid? DashboardId { get; init; }
}

public sealed record CameraLayerSettings
{
    /// <summary>The video device in the "clientId+name" format the Live Capture step used.</summary>
    public string? VideoDevice { get; init; }
    public bool EnableAudio { get; init; }
}

/// <summary>The venue's time, kept up to date on screen by the player (not by the server).</summary>
public sealed record ClockLayerSettings
{
    public SceneClockFormat Format { get; init; } = SceneClockFormat.Time;
    public string Label { get; init; } = string.Empty;
    public SceneTextAlign Align { get; init; } = SceneTextAlign.Centre;
    public string? Colour { get; init; }
}

/// <summary>
/// Counts down to a time of day (venue time), such as doors opening. Once it's passed for the day,
/// shows <see cref="DoneText"/> instead.
/// </summary>
public sealed record CountdownLayerSettings
{
    public TimeOnly Target { get; init; } = new(12, 0);
    public string Label { get; init; } = "Starting in";
    public string DoneText { get; init; } = "Starting now!";
    public SceneTextAlign Align { get; init; } = SceneTextAlign.Centre;
    public string? Colour { get; init; }
}

/// <summary>A QR code for a web address, with an optional line under it.</summary>
public sealed record QrCodeLayerSettings
{
    public string Url { get; init; } = string.Empty;
    public string Caption { get; init; } = string.Empty;
}

/// <summary>Pictures that take turns, fading from one to the next.</summary>
public sealed record SlideshowLayerSettings
{
    public List<Guid> FileIds { get; init; } = [];
    public int SecondsEach { get; init; } = 6;
    public SceneImageFit Fit { get; init; } = SceneImageFit.Cover;
}

public static class SceneLayerSettingsJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize<T>(T settings) => JsonSerializer.Serialize(settings, Options);

    /// <summary>A missing or unreadable value gives the kind's defaults rather than throwing.</summary>
    public static T Deserialize<T>(string? json) where T : new()
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new T();
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }
}
