using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;

namespace Lanyard.App.Components.Clients.History;

/// <summary>A block on the timeline's strip, in percent of the day. Kind is "off", "game" or "none" (nothing known).</summary>
public record KioskDayBar(double Left, double Width, string Kind);

/// <summary>What the Logs section shows. Without times, the whole day.</summary>
public record KioskLogPeriod(DateOnly Day, TimeOnly? From = null, TimeOnly? To = null);

/// <summary>How the Timeline, Logs and Laser games sections of a kiosk's page put things.</summary>
public static class KioskHistoryDisplay
{
    /// <summary>The first kiosk version that keeps its log and laser games on its disk.</summary>
    public const string MinimumClientVersion = "1.0.57";

    /// <summary>How long a kiosk keeps them.</summary>
    public const int DaysOnKiosk = 14;

    /// <summary>How long the server keeps the timeline.</summary>
    public const int DaysOnTimeline = 90;

    private static readonly TimeSpan EitherSide = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestLog = TimeSpan.FromHours(1);

    // The kiosk's clock and the server's can differ a little.
    private static readonly TimeSpan SameGame = TimeSpan.FromMinutes(3);

    public static bool NeedsUpdate(string? version) =>
        ClientVersionFormat.TryNormalize(version, out string known) && ClientVersionFormat.Compare(known, MinimumClientVersion) < 0;

    /// <summary>The day's strip. What isn't covered by a bar was online.</summary>
    public static List<KioskDayBar> Bars(IEnumerable<KioskTimelineEntry> entries, DateOnly day, DateTime? keptSinceUtc, DateTime nowUtc)
    {
        List<KioskDayBar> bars = [];

        Add(DateTime.MinValue, keptSinceUtc ?? nowUtc, "none");

        foreach (KioskTimelineEntry entry in entries)
        {
            if (entry.Kind == KioskTimelineKind.LaserGame)
            {
                Add(entry.AtUtc, entry.UntilUtc ?? entry.AtUtc, "game");
            }
            else if (WasAway(entry))
            {
                Add(entry.AtUtc, entry.UntilUtc ?? nowUtc, "off");
            }
        }

        Add(nowUtc, DateTime.MaxValue, "none");

        return bars;

        void Add(DateTime fromUtc, DateTime toUtc, string kind)
        {
            // In the hour that repeats when the clocks go back, something can end at an earlier time than it began.
            (double from, double to) = Percent(fromUtc) is double a && Percent(toUtc) is double b && a <= b ? (a, b) : (Percent(toUtc), Percent(fromUtc));

            // A game with no end is still a mark, but nothing outside the day is.
            if (to > from || kind == "game" && from is > 0 and < 100)
            {
                bars.Add(new KioskDayBar(from, to - from, kind));
            }
        }

        // By the clock on the wall, as the hours under the strip are.
        double Percent(DateTime utc)
        {
            if (utc <= RotaTime.StartOfDayUtc(day))
            {
                return 0;
            }

            return utc >= RotaTime.StartOfDayUtc(day.AddDays(1)) ? 100 : RotaTime.ToVenueLocal(utc).TimeOfDay / TimeSpan.FromDays(1) * 100;
        }
    }

    // A restart with no length never lost its connection for long enough to notice.
    private static bool WasAway(KioskTimelineEntry entry) => entry.Kind switch
    {
        KioskTimelineKind.Offline or KioskTimelineKind.ServerRestarted => true,
        KioskTimelineKind.AppRestarted or KioskTimelineKind.AppCrashed or KioskTimelineKind.PcRestarted or KioskTimelineKind.VersionChanged => entry.UntilUtc is not null,
        _ => false
    };

    /// <summary>When it happened, or the date for something that was already going on when the day began.</summary>
    public static string Time(KioskTimelineEntry entry, DateOnly day)
    {
        DateTime local = RotaTime.ToVenueLocal(entry.AtUtc);

        return local.ToString(DateOnly.FromDateTime(local) == day ? "HH:mm" : "d MMM", RotaFormat.Uk);
    }

    public static string Icon(KioskTimelineKind kind) => kind switch
    {
        KioskTimelineKind.Offline => "wifi-off",
        KioskTimelineKind.Reconnected => "circle-check",
        KioskTimelineKind.ServerRestarted or KioskTimelineKind.AppRestarted or KioskTimelineKind.AppCrashed or KioskTimelineKind.PcRestarted => "refresh-cw",
        KioskTimelineKind.VersionChanged => "download",
        KioskTimelineKind.Camera => "video",
        KioskTimelineKind.Screen => "monitor",
        KioskTimelineKind.Cue => "triangle-exclamation-point",
        KioskTimelineKind.LaserGame => "zap",
        KioskTimelineKind.SelfTest => "list-checks",
        _ => "bell"
    };

    public static string? Tone(KioskTimelineEntry entry) =>
        !entry.IsProblem ? null
        : entry.Kind is KioskTimelineKind.Offline or KioskTimelineKind.AppCrashed or KioskTimelineKind.PcRestarted ? "bad"
        : "warn";

    /// <summary>The part of the log that may say why something happened.</summary>
    public static KioskLogPeriod LogAround(KioskTimelineEntry entry, DateOnly shownOn)
    {
        DateTime at = RotaTime.ToVenueLocal(entry.AtUtc);
        DateTime until = RotaTime.ToVenueLocal(entry.UntilUtc ?? entry.AtUtc) + EitherSide;
        DateOnly day = DateOnly.FromDateTime(at) < shownOn ? DateOnly.FromDateTime(at) : shownOn;

        DateTime from = at - EitherSide;
        DateTime to = until < at + LongestLog ? until : at + LongestLog;
        DateTime midnight = day.ToDateTime(TimeOnly.MinValue);

        return new KioskLogPeriod(
            day,
            TimeOnly.FromDateTime(from < midnight ? midnight : from),
            TimeOnly.FromDateTime(to >= midnight.AddDays(1) ? midnight.AddDays(1).AddMinutes(-1) : to));
    }

    /// <summary>The time a period covers. In the hour that repeats when the clocks go back, it's all of both.</summary>
    public static (DateTime FromUtc, DateTime ToUtc) Covers(KioskLogPeriod period)
    {
        DateTime from = RotaTime.ToUtc(period.Day, period.From ?? TimeOnly.MinValue);

        // An unclear time is taken as the later one, which is right for the end but not for the start.
        if (RotaTime.ToVenueLocal(from.AddHours(-1)) == RotaTime.ToVenueLocal(from))
        {
            from = from.AddHours(-1);
        }

        DateTime to = period.To is TimeOnly until ? RotaTime.ToUtc(period.Day, until).AddMinutes(1) : RotaTime.StartOfDayUtc(period.Day.AddDays(1));

        return (from, to.AddTicks(-1));
    }

    /// <summary>When the recording of a game on the timeline can have started.</summary>
    public static (DateTime FromUtc, DateTime ToUtc) MayHaveStarted(KioskTimelineEntry game) =>
        (game.AtUtc - (game.OnlyEndSeen ? KioskTimelineBuilder.LongestGame : SameGame), game.AtUtc + SameGame);

    /// <summary>The kiosk's recording of a game on the timeline, or null.</summary>
    public static RecordedLaserGameDTO? RecordingOf(KioskTimelineEntry game, IEnumerable<RecordedLaserGameDTO> recordings) =>
        recordings
            .Select(x => (Recording: x, Apart: ((game.OnlyEndSeen ? x.EndedUtc : x.StartedUtc) - game.AtUtc)?.Duration()))
            .Where(x => x.Apart <= SameGame)
            .OrderBy(x => x.Apart)
            .Select(x => x.Recording)
            .FirstOrDefault();

    /// <summary>What a packet says, in words, or null for one Lanyard can't read.</summary>
    public static string? Says(LaserPacketDescription packet)
    {
        if (!packet.Recognised)
        {
            return null;
        }

        Dictionary<string, string> fields = new(packet.Fields);

        return packet.Kind switch
        {
            "Game status" => Status(fields["status"]),
            "Time left" => $"{fields["secondsLeft"]} seconds, {Mode(fields["mode"])}",
            "Hit" => $"Gun {fields["gunHit"]}, by gun {fields["shotByGun"]}",
            "Player score" => $"Gun {fields["gun"]}, {Team(fields["team"])}: {fields["score"]} points, {fields["accuracy"]}% accuracy",
            _ => string.Join(", ", packet.Fields.Select(x => x.Value))
        };
    }

    private static string Status(string status) => status switch
    {
        nameof(GameStatus.InGame) => "In game",
        nameof(GameStatus.NotStarted) => "Not started",
        nameof(GameStatus.GetReady) => "Get ready",
        _ => status
    };

    private static string Mode(string mode) =>
        Enum.TryParse(mode, out GameMode known) && ArenaScreenDirector.ModeName(known) is string name ? name : $"{mode} mode";

    private static string Team(string team) => team is "red" or "green" ? team : $"team {team}";

    /// <summary>Minutes and seconds from the start of the game.</summary>
    public static string Offset(long offsetMs)
    {
        long seconds = Math.Abs(offsetMs) / 1000;

        return $"{(offsetMs < 0 && seconds > 0 ? "-" : null)}{seconds / 60}:{seconds % 60:00}";
    }
}
