using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;

namespace Lanyard.Application.Services.Clients;

public enum NightlySelfTestStep
{
    /// <summary>Nothing is due.</summary>
    None,

    /// <summary>It's due, but can't start yet.</summary>
    Wait,

    Run,
    Skip
}

/// <summary>What stops a nightly self-test for now. The order is the order they're looked for in.</summary>
public enum NightlySelfTestBlock
{
    None,
    Offline,
    LaserGame,
    Announcement,
    Music,
    Recording,
    OtherSelfTest
}

/// <summary>When a kiosk's nightly self-test runs, waits or is skipped.</summary>
public static class NightlySelfTestSchedule
{
    /// <summary>How long after the scheduled restart, so the kiosk has everything open again.</summary>
    public static readonly TimeSpan AfterRestart = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan WaitFor = TimeSpan.FromHours(1);

    /// <summary>How long a kiosk must have been connected, for one that restarted late.</summary>
    public static readonly TimeSpan SettledAfter = TimeSpan.FromMinutes(2);

    // Later than this the server itself was off, and a test that beeps shouldn't turn up in the morning.
    private static readonly TimeSpan TooLateAfter = WaitFor + TimeSpan.FromMinutes(30);

    /// <summary>With no scheduled restart, it runs at its own time.</summary>
    public static bool FollowsRestart(Client kiosk) => kiosk.NightlyTestAfterRestart && kiosk.AutoRestartEnabled;

    /// <summary>Whether when it last restarted decides the night: only the kiosk knows the days of a restart that isn't daily.</summary>
    public static bool NeedsLastRestart(Client kiosk) => FollowsRestart(kiosk) && !RestartsDaily(kiosk);

    /// <summary>When the latest test was due, or null if none has been yet.</summary>
    public static DateTime? LatestDueUtc(Client kiosk, DateTime? lastScheduledRestartUtc, DateTime nowUtc)
    {
        if (!FollowsRestart(kiosk))
        {
            return Latest(kiosk.NightlyTestTime, nowUtc);
        }

        if (RestartsDaily(kiosk))
        {
            return Latest(kiosk.AutoRestartTimeOfDay, nowUtc - AfterRestart) + AfterRestart;
        }

        return lastScheduledRestartUtc is DateTime restart && restart + AfterRestart <= nowUtc ? restart + AfterRestart : null;
    }

    public static NightlySelfTestStep Decide(DateTime? dueUtc, DateTime? handledUtc, NightlySelfTestBlock block, DateTime nowUtc)
    {
        if (dueUtc is not DateTime due || handledUtc >= due || nowUtc - due > TooLateAfter)
        {
            return NightlySelfTestStep.None;
        }

        if (block == NightlySelfTestBlock.None)
        {
            return NightlySelfTestStep.Run;
        }

        return nowUtc - due >= WaitFor ? NightlySelfTestStep.Skip : NightlySelfTestStep.Wait;
    }

    public static string Reason(NightlySelfTestBlock block) => block switch
    {
        NightlySelfTestBlock.Offline => "The kiosk was offline",
        NightlySelfTestBlock.LaserGame => "A laser game was still on after an hour",
        NightlySelfTestBlock.Announcement => "An announcement was still playing after an hour",
        NightlySelfTestBlock.Music => "Music was still playing after an hour",
        NightlySelfTestBlock.Recording => "A game was still being recorded or replayed after an hour",
        _ => "Another self-test was still running after an hour"
    };

    private static bool RestartsDaily(Client kiosk) => kiosk is { AutoRestartIntervalUnit: RestartIntervalUnit.Day, AutoRestartIntervalCount: 1 };

    // The last time it was this time of day at the venue.
    private static DateTime Latest(TimeOnly time, DateTime nowUtc)
    {
        DateOnly today = RotaTime.LocalDate(nowUtc);
        DateTime due = RotaTime.ToUtc(today, time);

        return due <= nowUtc ? due : RotaTime.ToUtc(today.AddDays(-1), time);
    }
}
