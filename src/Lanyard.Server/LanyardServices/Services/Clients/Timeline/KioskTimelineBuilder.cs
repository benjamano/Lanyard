using System.Globalization;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Kiosk;

namespace Lanyard.Application.Services.Clients;

public enum KioskTimelineKind
{
    Offline,
    Reconnected,
    ServerRestarted,
    AppRestarted,
    AppCrashed,
    PcRestarted,
    VersionChanged,
    Camera,
    Screen,
    Cue,
    LaserGame,
    Alert,
    SelfTest
}

/// <summary>One line of a kiosk's timeline. UntilUtc is null for something with no length, or that hasn't finished.</summary>
public record KioskTimelineEntry(DateTime AtUtc, DateTime? UntilUtc, KioskTimelineKind Kind, string What, string? Detail, bool IsProblem)
{
    /// <summary>True for a laser game nobody saw start, so AtUtc is when it ended.</summary>
    public bool OnlyEndSeen { get; init; }
}

/// <summary>
/// Turns a kiosk's raw events into the lines people and agents read. One thing that happened is one
/// line: an app that crashed also dropped its connection, and that isn't two problems.
/// </summary>
public static class KioskTimelineBuilder
{
    private static readonly CultureInfo Uk = CultureInfo.GetCultureInfo("en-GB");

    // Longer offline than this and the restart isn't the whole story, so both are shown.
    private static readonly TimeSpan ShortAbsence = TimeSpan.FromMinutes(10);

    // A dropped connection can take a while to be noticed, so a restart can seem to come first.
    private static readonly TimeSpan Around = TimeSpan.FromMinutes(2);

    // No game lasts anything like this.
    public static readonly TimeSpan LongestGame = TimeSpan.FromHours(2);

    private static readonly TimeSpan CameraGroupGap = TimeSpan.FromMinutes(15);

    private sealed record Absence(DateTime StartUtc, DateTime? EndUtc, bool ServerRestarted);

    /// <param name="events">Oldest first. May start before the period being shown, so what was already going on is known.</param>
    public static List<KioskTimelineEntry> Build(IReadOnlyList<KioskEvent> events, IReadOnlyDictionary<Guid, string> showNames, DateTime nowUtc)
    {
        List<KioskTimelineEntry> entries = [];

        List<Absence> absences = Absences(events, entries);

        AddRestarts(events, absences, nowUtc, entries);
        AddCamera(events, absences, entries);
        AddScreens(events, absences, showNames, entries);
        AddCues(events, showNames, entries);
        AddGames(events, absences, nowUtc, entries);

        return [.. entries.OrderBy(x => x.AtUtc)];
    }

    private static List<Absence> Absences(IReadOnlyList<KioskEvent> events, List<KioskTimelineEntry> entries)
    {
        List<Absence> absences = [];
        KioskEvent? left = null;
        bool known = false;

        foreach (KioskEvent e in events)
        {
            bool byServer = e.Cause == KioskEventCause.ServerRestarted;

            if (e.Kind == KioskEventKind.Disconnected)
            {
                left ??= e;
                known = true;
            }
            else if (e.Kind == KioskEventKind.Connected)
            {
                if (left is not null)
                {
                    absences.Add(new Absence(left.AtUtc, e.AtUtc, left.Cause == KioskEventCause.ServerRestarted));
                    left = null;
                }
                else if (byServer)
                {
                    absences.Add(new Absence(e.AtUtc, e.AtUtc, true));
                }
                else if (known)
                {
                    entries.Add(new KioskTimelineEntry(e.AtUtc, null, KioskTimelineKind.Reconnected, "Reconnected", "Its connection dropped for a moment", false));
                }

                known = true;
            }
        }

        if (left is not null)
        {
            absences.Add(new Absence(left.AtUtc, null, left.Cause == KioskEventCause.ServerRestarted));
        }

        return absences;
    }

    private static void AddRestarts(IReadOnlyList<KioskEvent> events, List<Absence> absences, DateTime nowUtc, List<KioskTimelineEntry> entries)
    {
        List<KioskEvent> restarts = [.. events.Where(x => x.Kind is KioskEventKind.AppRestarted or KioskEventKind.PcRestarted or KioskEventKind.VersionChanged)];

        // Each belongs to one absence at most, or two restarts in a row would look like one.
        ILookup<Absence, KioskEvent> byAbsence = restarts
            .Select(x => (Restart: x, Absence: absences.Where(a => Distance(a, x.AtUtc) <= Around).MinBy(a => Distance(a, x.AtUtc))))
            .Where(x => x.Absence is not null)
            .ToLookup(x => x.Absence!, x => x.Restart);

        foreach (Absence absence in absences)
        {
            DateTime? end = absence.EndUtc;
            List<KioskEvent> during = [.. byAbsence[absence]];

            if (during.Count > 0 && end - absence.StartUtc <= ShortAbsence)
            {
                restarts.RemoveAll(during.Contains);
                KioskEvent main = during.MinBy(Importance)!;
                bool gone = end > absence.StartUtc;

                entries.Add(Restart(main, during, absence.StartUtc, gone ? end : null, gone ? $"Back after {Length(end!.Value - absence.StartUtc)}" : null));
                continue;
            }

            entries.Add(absence.ServerRestarted && (end ?? nowUtc) - absence.StartUtc <= ShortAbsence
                ? new KioskTimelineEntry(absence.StartUtc, end, KioskTimelineKind.ServerRestarted, "Lanyard restarted", end is null ? "The kiosk hasn't come back yet" : "The kiosk reconnected by itself", false)
                : new KioskTimelineEntry(absence.StartUtc, end, KioskTimelineKind.Offline, "Went offline",
                    end is DateTime back ? $"Back at {Clock(back, absence.StartUtc)}, after {Length(back - absence.StartUtc)}" : "Not back yet", true));
        }

        while (restarts.Count > 0)
        {
            List<KioskEvent> together = [.. restarts.TakeWhile(x => x.AtUtc - restarts[0].AtUtc <= Around)];
            restarts.RemoveRange(0, together.Count);

            KioskEvent main = together.MinBy(Importance)!;
            entries.Add(Restart(main, together, main.AtUtc, null, null));
        }
    }

    private static TimeSpan Distance(Absence absence, DateTime atUtc) =>
        atUtc < absence.StartUtc ? absence.StartUtc - atUtc
        : atUtc > absence.EndUtc ? atUtc - absence.EndUtc.Value
        : TimeSpan.Zero;

    private static int Importance(KioskEvent e) => e.Kind switch
    {
        KioskEventKind.VersionChanged => 0,
        KioskEventKind.PcRestarted => 1,
        _ => e.Cause == KioskEventCause.Unexpected ? 2 : 3
    };

    private static KioskTimelineEntry Restart(KioskEvent main, List<KioskEvent> together, DateTime atUtc, DateTime? untilUtc, string? back)
    {
        (KioskTimelineKind kind, string what) = main.Kind switch
        {
            KioskEventKind.VersionChanged => (KioskTimelineKind.VersionChanged,
                $"{(IsOlder(main.ToVersion, main.FromVersion) ? "Moved back" : "Updated")} from {main.FromVersion} to {main.ToVersion}"),
            KioskEventKind.PcRestarted => (KioskTimelineKind.PcRestarted, main.Cause switch
            {
                KioskEventCause.Scheduled => "PC restarted on schedule",
                KioskEventCause.Requested => "PC restarted from Lanyard",
                _ => "PC restarted"
            }),
            _ => main.Cause switch
            {
                KioskEventCause.Unexpected => (KioskTimelineKind.AppCrashed, "App stopped unexpectedly and restarted"),
                KioskEventCause.Requested => (KioskTimelineKind.AppRestarted, "App restarted from Lanyard"),
                KioskEventCause.Update => (KioskTimelineKind.AppRestarted, "App restarted to update"),
                _ => (KioskTimelineKind.AppRestarted, "App restarted")
            }
        };

        int restarts = together.Count(x => x.Kind != KioskEventKind.VersionChanged);
        string?[] details = [restarts > 1 ? $"Restarted {restarts} times" : null, back];
        string detail = string.Join(". ", details.OfType<string>());

        // A PC nobody asked to restart may have lost power.
        bool problem = kind == KioskTimelineKind.AppCrashed || kind == KioskTimelineKind.PcRestarted && main.Cause is null;

        return new KioskTimelineEntry(atUtc, untilUtc, kind, what, detail.Length == 0 ? null : detail, problem);
    }

    private static bool IsOlder(string? version, string? than) =>
        Version.TryParse(version?.Split('-', '+')[0], out Version? a) && Version.TryParse(than?.Split('-', '+')[0], out Version? b) && a < b;

    private static void AddCamera(IReadOnlyList<KioskEvent> events, List<Absence> absences, List<KioskTimelineEntry> entries)
    {
        List<(DateTime Lost, DateTime? Back)> drops = [];

        foreach (KioskEvent e in events)
        {
            if (e.Kind == KioskEventKind.CameraLost)
            {
                // Noted again after a reconnection, when it was lost all along.
                if (drops.Count == 0 || drops[^1].Back is not null || WentWithKiosk(drops[^1].Lost))
                {
                    drops.Add((e.AtUtc, null));
                }
            }
            else if (e.Kind == KioskEventKind.CameraBack && drops.Count > 0 && drops[^1].Back is null)
            {
                drops[^1] = (drops[^1].Lost, e.AtUtc);
            }
        }

        // With the whole kiosk away, of course its camera is too. One that still doesn't work once
        // the kiosk is back is noted again.
        drops.RemoveAll(x => WentWithKiosk(x.Lost));

        bool WentWithKiosk(DateTime lost) => absences.Any(x => lost >= x.StartUtc - Around && lost <= (x.EndUtc ?? DateTime.MaxValue));

        while (drops.Count > 0)
        {
            int count = 1;

            while (count < drops.Count && drops[count].Lost - (drops[count - 1].Back ?? drops[count - 1].Lost) <= CameraGroupGap)
            {
                count++;
            }

            DateTime first = drops[0].Lost;
            DateTime? back = drops[count - 1].Back;
            drops.RemoveRange(0, count);

            string detail = back is not DateTime end ? "No picture since"
                : count > 1 ? $"Steady again from {Clock(end, first)}"
                : $"Back after {Length(end - first)}";

            entries.Add(new KioskTimelineEntry(first, back, KioskTimelineKind.Camera, count > 1 ? $"Camera dropped {count} times" : "Camera dropped", detail, true));
        }
    }

    private static void AddScreens(IReadOnlyList<KioskEvent> events, List<Absence> absences, IReadOnlyDictionary<Guid, string> showNames, List<KioskTimelineEntry> entries)
    {
        foreach (IGrouping<int, KioskEvent> screen in events
            .Where(x => x.Kind is KioskEventKind.ScreenStarted or KioskEventKind.ScreenStopped && x.DisplayIndex is not null)
            .GroupBy(x => x.DisplayIndex!.Value))
        {
            string name = DisplayIdentifyRules.ScreenTitle(screen.Key);
            List<KioskEvent> changes = [.. screen];
            Guid? showing = null;

            for (int i = 0; i < changes.Count; i++)
            {
                KioskEvent e = changes[i];

                if (e.Kind == KioskEventKind.ScreenStarted)
                {
                    // A page that reloads, or a kiosk that restarts, starts the same show again.
                    if (e.ShowId != showing)
                    {
                        showing = e.ShowId;
                        entries.Add(new KioskTimelineEntry(e.AtUtc, null, KioskTimelineKind.Screen, $"{name} changed to {Show(e.ShowId, showNames)}", null, false));
                    }
                }
                // A show that's replaced stops just after the new one starts, and one whose kiosk has
                // gone away stops with it and starts again when it's back.
                else if (e.ShowId == showing
                    && !absences.Any(x => e.AtUtc >= x.StartUtc - Around && e.AtUtc <= (x.EndUtc ?? DateTime.MaxValue - Around) + Around)
                    && !changes.Skip(i + 1).Any(x => x.Kind == KioskEventKind.ScreenStarted && x.AtUtc - e.AtUtc <= Around))
                {
                    showing = null;
                    entries.Add(new KioskTimelineEntry(e.AtUtc, null, KioskTimelineKind.Screen, $"{name} stopped showing {Show(e.ShowId, showNames)}", null, false));
                }
            }
        }
    }

    // Several cues of one scene fail together when their kiosk is away.
    private static void AddCues(IReadOnlyList<KioskEvent> events, IReadOnlyDictionary<Guid, string> showNames, List<KioskTimelineEntry> entries)
    {
        foreach (IGrouping<Guid?, KioskEvent> show in events.Where(x => x.Kind == KioskEventKind.CueFailed).GroupBy(x => x.ShowId))
        {
            List<KioskEvent> failed = [.. show];

            while (failed.Count > 0)
            {
                int together = failed.TakeWhile(x => x.AtUtc - failed[0].AtUtc <= Around).Count();

                entries.Add(new KioskTimelineEntry(failed[0].AtUtc, null, KioskTimelineKind.Cue,
                    together == 1 ? $"A cue in {Show(show.Key, showNames)} didn't run" : $"{together} cues in {Show(show.Key, showNames)} didn't run", null, true));
                failed.RemoveRange(0, together);
            }
        }
    }

    private static string Show(Guid? id, IReadOnlyDictionary<Guid, string> names) =>
        id is Guid show && names.TryGetValue(show, out string? name) ? $"“{name}”" : "a show that has been deleted";

    private static void AddGames(IReadOnlyList<KioskEvent> events, List<Absence> absences, DateTime nowUtc, List<KioskTimelineEntry> entries)
    {
        KioskEvent? started = null;

        foreach (KioskEvent e in events)
        {
            if (e.Kind == KioskEventKind.GameStarted)
            {
                AddUnfinished();
                started = e;
            }
            else if (e.Kind == KioskEventKind.GameEnded)
            {
                // The end of another game, whose start was missed while the kiosk was away.
                if (started is not null && (e.AtUtc - started.AtUtc > LongestGame
                    || absences.Any(x => x.StartUtc >= started.AtUtc && x.EndUtc <= e.AtUtc && x.EndUtc - x.StartUtc > ShortAbsence)))
                {
                    AddUnfinished();
                    started = null;
                }

                string guns = e.GunCount == 1 ? "1 gun" : $"{e.GunCount ?? 0} guns";

                entries.Add(started is not null
                    ? new KioskTimelineEntry(started.AtUtc, e.AtUtc, KioskTimelineKind.LaserGame, "Laser game", $"{Length(e.AtUtc - started.AtUtc)}, {guns}", false)
                    : new KioskTimelineEntry(e.AtUtc, null, KioskTimelineKind.LaserGame, "Laser game ended", $"{guns}. The kiosk wasn't connected when it started", false) { OnlyEndSeen = true });
                started = null;
            }
        }

        AddUnfinished(last: true);

        void AddUnfinished(bool last = false)
        {
            if (started is not null)
            {
                string detail = last && nowUtc - started.AtUtc < LongestGame ? "Still playing" : "Its end wasn't seen";
                entries.Add(new KioskTimelineEntry(started.AtUtc, null, KioskTimelineKind.LaserGame, "Laser game", detail, false));
            }
        }
    }

    private static string Clock(DateTime utc, DateTime sameDayAsUtc)
    {
        DateTime local = RotaTime.ToVenueLocal(utc);

        return local.Date == RotaTime.ToVenueLocal(sameDayAsUtc).Date ? local.ToString("HH:mm", Uk) : local.ToString("HH:mm 'on' ddd d MMM", Uk);
    }

    public static string Length(TimeSpan length)
    {
        return length.TotalSeconds < 90 ? Count(Math.Max(1, (int)Math.Round(length.TotalSeconds)), "second")
            : length.TotalMinutes < 90 ? Count((int)Math.Round(length.TotalMinutes), "minute")
            : length.TotalHours < 36 ? Count((int)Math.Round(length.TotalHours), "hour")
            : Count((int)Math.Round(length.TotalDays), "day");

        static string Count(int number, string unit) => number == 1 ? $"1 {unit}" : $"{number} {unit}s";
    }
}
