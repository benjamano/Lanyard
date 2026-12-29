using System.Globalization;
using Humanizer;
using Lanyard.App.Components.UI;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;

namespace Lanyard.App.Components.Clients;

/// <summary>Wording and colours for kiosk self-test results, kept out of the markup so it can be tested.</summary>
public static class KioskSelfTestDisplay
{
    public static string OutcomeLabel(SelfTestOutcome outcome) => outcome switch
    {
        SelfTestOutcome.Pass => "Passed",
        SelfTestOutcome.Warn => "Check",
        SelfTestOutcome.Fail => "Failed",
        SelfTestOutcome.Skipped => "Skipped",
        SelfTestOutcome.NotConfigured => "Not set up",
        _ => "Unknown"
    };

    public static string OutcomeIcon(SelfTestOutcome outcome) => outcome switch
    {
        SelfTestOutcome.Pass => "circle-check",
        SelfTestOutcome.Warn => "triangle-exclamation-point",
        SelfTestOutcome.Fail => "circle-x",
        _ => "circle-minus"
    };

    /// <summary>A CSS modifier for the row, e.g. "self-test-check-fail".</summary>
    public static string OutcomeClass(SelfTestOutcome outcome) => outcome switch
    {
        SelfTestOutcome.Pass => "self-test-check-pass",
        SelfTestOutcome.Warn => "self-test-check-warn",
        SelfTestOutcome.Fail => "self-test-check-fail",
        _ => "self-test-check-neutral"
    };

    /// <summary>
    /// One line for the top of the results, e.g. "2 problems and 1 warning". Null when the kiosk
    /// didn't return a checklist; the run's error says why instead.
    /// </summary>
    public static string? Summary(KioskSelfTestRunView run)
    {
        if (run.Status != ClientSelfTestStatus.Completed)
        {
            return null;
        }

        int fails = run.Count(SelfTestOutcome.Fail);
        int warns = run.Count(SelfTestOutcome.Warn);

        if (fails == 0 && warns == 0)
        {
            return "Everything passed";
        }

        List<string> parts = [];

        if (fails > 0)
        {
            parts.Add(fails == 1 ? "1 problem" : $"{fails} problems");
        }

        if (warns > 0)
        {
            parts.Add(warns == 1 ? "1 thing to check" : $"{warns} things to check");
        }

        return string.Join(" and ", parts);
    }

    public static LyTone Tone(KioskSelfTestRunView run) => run.Status switch
    {
        ClientSelfTestStatus.Skipped => LyTone.Neutral,
        ClientSelfTestStatus.Completed when run.Count(SelfTestOutcome.Fail) == 0 =>
            run.Count(SelfTestOutcome.Warn) > 0 ? LyTone.Warning : LyTone.Success,
        _ => LyTone.Danger
    };

    /// <summary>A short outcome for the history list, e.g. "Everything passed" or "Kiosk didn't reply".</summary>
    public static string ShortResult(KioskSelfTestRunView run) => run.Status switch
    {
        ClientSelfTestStatus.Completed => Summary(run)!,
        ClientSelfTestStatus.TimedOut => "Kiosk didn't reply",
        ClientSelfTestStatus.KioskTooOld => "Kiosk needs updating",
        ClientSelfTestStatus.Skipped => "Skipped",
        _ => "Didn't finish"
    };

    /// <summary>The line under a run in the list: what went wrong, why it was skipped, or what was tested.</summary>
    public static string? RowDetail(KioskSelfTestRunView run)
    {
        if (run.Status != ClientSelfTestStatus.Completed)
        {
            return run.Error;
        }

        List<(string, SelfTestOutcome, string?)> checks = [.. run.Groups.SelectMany(g => g.Checks).Select(x => (x.Key, x.Outcome, x.Code))];

        return KioskSelfTestCatalogue.Problems(checks, SelfTestOutcome.Fail)
            ?? KioskSelfTestCatalogue.Problems(checks, SelfTestOutcome.Warn)
            ?? Tested(run);
    }

    /// <summary>"6 things tested", or "Speakers and lights, with the beep" for a few.</summary>
    public static string Tested(KioskSelfTestRunView run)
    {
        List<SelfTestParts> main = [.. SelfTestPicks.Main.Where(x => run.Parts is SelfTestParts parts
            ? parts.HasFlag(x)
            : run.Groups.SelectMany(g => g.Checks).Any(c => SelfTestPicks.PartOf(c.Key) == x))];

        if (main.Count > 3)
        {
            return $"{main.Count} things tested";
        }

        string names = main.Select(PartName).Select((x, i) => i == 0 ? x : char.ToLowerInvariant(x[0]) + x[1..]).Humanize("and");
        List<string> extras = [];

        if (run.Parts?.HasFlag(SelfTestParts.Beep) == true)
        {
            extras.Add("the beep");
        }

        if (run.Parts?.HasFlag(SelfTestParts.Flash) == true)
        {
            extras.Add("the flash");
        }

        return extras.Count == 0 ? names : $"{names}, with {extras.Humanize("and")}";
    }

    /// <summary>The beep or flash left out of a test of that part. Null when nothing was, or it isn't known.</summary>
    public static string? NotPicked(KioskSelfTestRunView run)
    {
        if (run.Status != ClientSelfTestStatus.Completed || run.Parts is not SelfTestParts parts)
        {
            return null;
        }

        List<string> left = [.. new[] { (SelfTestParts.Speakers, SelfTestParts.Beep, "the beep"), (SelfTestParts.Lights, SelfTestParts.Flash, "the light flash") }
            .Where(x => parts.HasFlag(x.Item1) && !parts.HasFlag(x.Item2))
            .Select(x => x.Item3)];

        return left.Count == 0 ? null : $"Not picked for this test: {string.Join(", ", left)}";
    }

    /// <summary>The groups with a problem before the rest, so nobody scrolls past passes to find it.</summary>
    public static IEnumerable<KioskSelfTestGroupView> WorstFirst(KioskSelfTestRunView run) =>
        run.Groups.OrderBy(g => g.Checks.Any(x => x.Outcome == SelfTestOutcome.Fail) ? 0 : g.Checks.Any(x => x.Outcome == SelfTestOutcome.Warn) ? 1 : 2);

    public static string PartName(SelfTestParts part) => part switch
    {
        SelfTestParts.LaserTag => "Laser tag",
        _ => part.ToString()
    };

    public static string PartCovers(SelfTestParts part, bool nightly) => part switch
    {
        SelfTestParts.Speakers => "Speakers connected, Windows sound",
        SelfTestParts.Lights => "Lighting box plugged in and sending",
        SelfTestParts.LaserTag => nightly ? "Network card connected and listening, not game messages" : "Network card, game messages arriving",
        SelfTestParts.Shows => "The part of Windows that draws shows",
        SelfTestParts.Screens => "Every screen connected",
        SelfTestParts.Camera => "Sends a picture",
        _ => string.Empty
    };

    /// <summary>"Every day at 04:00", from the kiosk's restart schedule.</summary>
    public static string RestartLabel(KioskSettingsValues values)
    {
        if (!values.AutoRestart)
        {
            return "No restart is scheduled";
        }

        string unit = values.RestartUnit.ToString().ToLowerInvariant();
        string every = values.RestartEvery == "1" || values.RestartUnit == RestartIntervalUnit.Month ? $"Every {unit}" : $"Every {values.RestartEvery} {unit}s";

        return values.RestartTime is TimeOnly time ? $"{every} at {time:HH:mm}" : every;
    }

    /// <summary>"Today, 04:05", "Yesterday, 04:05" or "Saturday 26 December, 15:20", in the venue's time.</summary>
    public static string When(DateTime utc, DateTime nowUtc)
    {
        DateTime local = RotaTime.ToVenueLocal(utc);
        DateOnly today = RotaTime.LocalDate(nowUtc);
        DateOnly day = DateOnly.FromDateTime(local);

        string name = day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : local.ToString("dddd d MMMM", CultureInfo.GetCultureInfo("en-GB"));

        return $"{name}, {local:HH:mm}";
    }

    /// <summary>"Nightly", "Ada Min", or a placeholder once the person's account has been erased.</summary>
    public static string RequestedBy(KioskSelfTestRunView run)
    {
        return run.IsNightly ? "Nightly" : string.IsNullOrWhiteSpace(run.RequestedByName) ? "a former member of staff" : run.RequestedByName;
    }

    /// <summary>
    /// What to tell someone standing by the kiosk to listen or look for, or null. The kiosk can't
    /// hear its own speakers, so "it played" only means Windows accepted the sound.
    /// </summary>
    public static string? AskSomeoneNearby(KioskSelfTestCheckView check) => (check.Key, check.Outcome) switch
    {
        (SelfTestCheckKeys.AudioTone, SelfTestOutcome.Pass) => "Did someone by the kiosk hear a short beep? If not, check the speakers or amplifier are on and not muted.",
        (SelfTestCheckKeys.DmxFlash, SelfTestOutcome.Pass) => "Did the lights flash? If not, check the DMX cable from the interface to the first light, and each light's DMX address.",
        _ => null
    };

    /// <summary>For the Health tab: "Last self-test 2 days ago: 1 problem".</summary>
    public static string HealthLine(KioskSelfTestRunView? latest, DateTime utcNow)
    {
        if (latest == null)
        {
            return "No self-test has been run on this kiosk.";
        }

        return $"Last self-test {KioskHealthDisplay.Ago(utcNow - latest.RequestedAtUtc)}: {char.ToLowerInvariant(ShortResult(latest)[0])}{ShortResult(latest)[1..]}.";
    }
}
