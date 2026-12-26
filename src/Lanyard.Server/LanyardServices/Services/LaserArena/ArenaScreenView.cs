using System.Text.Json.Serialization;

namespace Lanyard.Application.Services.LaserArena;

/// <summary>What the Arena screen is showing. Sent to laserArena.js in lower case.</summary>
[JsonConverter(typeof(ArenaNameConverter<ArenaPhase>))]
public enum ArenaPhase
{
    /// <summary>Between games: the Hall of Fame, what's next, or the venue.</summary>
    Idle,
    Ready,
    Game,
    /// <summary>The result, filling the screen.</summary>
    Winner,
    /// <summary>The top three.</summary>
    Podium,
    /// <summary>Everyone's final score.</summary>
    Scores,
    /// <summary>The code that opens the game on a phone, filling the screen.</summary>
    Code
}

[JsonConverter(typeof(ArenaNameConverter<ArenaIdlePage>))]
public enum ArenaIdlePage
{
    Scores,
    Accuracy,
    Next,
    /// <summary>The venue and its opening hours, before the first game of the day.</summary>
    Quiet,
    /// <summary>The Hall of Fame with nothing in it yet.</summary>
    Empty
}

public sealed class ArenaNameConverter<T>() : JsonStringEnumConverter<T>(System.Text.Json.JsonNamingPolicy.CamelCase) where T : struct, Enum;

/// <summary>One gun. Team is "red", "green", or null when it has none.</summary>
public sealed record ArenaPlayer(int Gun, string Label, bool Named, string? Team, int Score, int Rank);

/// <summary>A Hall of Fame place. When is its day and time as two lines ("Saturday", "14:20").</summary>
public sealed record ArenaRecord(int Value, int Gun, string Label, bool Named, IReadOnlyList<string> When, string WhenShort);

/// <summary>
/// A party still to come. Only its type, time and room: a booking's title carries the child's name
/// and age, or who hired the venue, and none of that may reach a public screen.
/// </summary>
public sealed record ArenaNextItem(string Time, string What, string? Room);

/// <summary>What the screen shows between games, before the page is picked.</summary>
public sealed record ArenaIdleData
{
    public static ArenaIdleData Empty { get; } = new();

    public string Venue { get; init; } = string.Empty;
    public string BrandHex { get; init; } = Infrastructure.Branding.BrandConstants.PrimaryColorHex;

    /// <summary>"this week", as in "Top scores this week".</summary>
    public string Period { get; init; } = string.Empty;

    /// <summary>"Open today 10:00 to 18:00", or null when the location's hours aren't set.</summary>
    public string? OpeningHours { get; init; }

    public bool PlayedToday { get; init; }
    public IReadOnlyList<ArenaRecord> TopScores { get; init; } = [];
    public IReadOnlyList<ArenaRecord> BestAccuracy { get; init; } = [];
    public IReadOnlyList<ArenaUpcoming> Upcoming { get; init; } = [];

    /// <summary>The kiosk's latest game, when it was saved and can be opened on a phone.</summary>
    public ArenaSharedGame? LatestGame { get; init; }

    /// <summary>Reading the latest game failed, so nothing is known about its code.</summary>
    public bool LatestGameFailed { get; init; }
}

/// <summary>A party with its start, so ones that have started drop off without another read.</summary>
public sealed record ArenaUpcoming(DateTime StartUtc, ArenaNextItem Item);

/// <summary>A game's QR code as an image, and when the game started and ended.</summary>
public sealed record ArenaSharedGame(string CodeImage, string StartedAt, DateTime EndedUtc);

/// <summary>The code on the screen. Time is when its game started ("15:40").</summary>
public sealed record ArenaCode(string Image, string Time);

public sealed record ArenaIdleView(
    ArenaIdlePage Page,
    string Venue,
    string Period,
    string? Open,
    IReadOnlyList<ArenaRecord> Scores,
    IReadOnlyList<ArenaRecord> Accuracy,
    IReadOnlyList<ArenaNextItem> Next);

/// <summary>Everything laserArena.js needs to draw the screen at one moment.</summary>
public sealed record ArenaScreenView
{
    /// <summary>Goes up with each new game, so the screen knows to start again.</summary>
    public int Game { get; init; }
    public ArenaPhase Phase { get; init; }

    /// <summary>Seconds left, once <see cref="Timed"/>.</summary>
    public int Time { get; init; }

    /// <summary>The kiosk has reported a time left in this game, which can take a few seconds.</summary>
    public bool Timed { get; init; }

    /// <summary>The game's length, or 0 when the kiosk doesn't know it.</summary>
    public int Total { get; init; }
    public string? Mode { get; init; }
    public bool Solo { get; init; }

    /// <summary>The kiosk has stopped sending scores mid-game.</summary>
    public bool Stale { get; init; }
    public string? LastUpdate { get; init; }
    public bool Replay { get; init; }

    /// <summary>Best first.</summary>
    public IReadOnlyList<ArenaPlayer> Players { get; init; } = [];
    public int Red { get; init; }
    public int Green { get; init; }

    /// <summary>"red", "green", "solo", or null while level.</summary>
    public string? Winner { get; init; }
    public string Result { get; init; } = string.Empty;

    public string Brand { get; init; } = string.Empty;
    public string OnBrand { get; init; } = string.Empty;
    public ArenaIdleView? Idle { get; init; }

    /// <summary>Fills the screen after the final scores, then stays beside the Hall of Fame until the next game.</summary>
    public ArenaCode? Code { get; init; }
}
