using System.Globalization;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Kiosk.Show;

/// <summary>
/// Venue time for clocks and countdowns. The server draws the first value; showPlayer.js keeps it
/// ticking every second (with the same Europe/London time zone), so the server never re-renders for it.
/// </summary>
public static class ShowTime
{
    private static readonly TimeZoneInfo Uk = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly CultureInfo EnGb = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>Settable for tests.</summary>
    public static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public static DateTime VenueNow() => TimeZoneInfo.ConvertTimeFromUtc(UtcNow(), Uk);

    public static string Clock(SceneClockFormat format)
    {
        DateTime now = VenueNow();

        return format switch
        {
            SceneClockFormat.TimeWithSeconds => now.ToString("HH:mm:ss", EnGb),
            SceneClockFormat.DateAndTime => now.ToString("ddd d MMM, HH:mm", EnGb),
            _ => now.ToString("HH:mm", EnGb),
        };
    }

    /// <summary>Today's <paramref name="target"/> (venue time) as Unix milliseconds, for the player to count down to.</summary>
    public static long TodayAtUnixMs(TimeOnly target)
    {
        DateTime local = DateTime.SpecifyKind(VenueNow().Date + target.ToTimeSpan(), DateTimeKind.Unspecified);

        // A time in the hour the clocks skip in spring doesn't exist that day: count to an hour later.
        if (Uk.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Uk)).ToUnixTimeMilliseconds();
    }

    /// <summary>Today's venue date as yyyy-MM-dd, so the player can tell when a countdown should move on a day.</summary>
    public static string VenueDate() => VenueNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>What a countdown shows right now: "4:59", "1:02:03", or the done text once it's passed.</summary>
    public static string Countdown(TimeOnly target, string doneText)
    {
        long remainingMs = TodayAtUnixMs(target) - new DateTimeOffset(UtcNow()).ToUnixTimeMilliseconds();
        return remainingMs <= 0 ? doneText : Format(TimeSpan.FromMilliseconds(remainingMs));
    }

    public static string Format(TimeSpan remaining)
    {
        int total = (int)Math.Ceiling(remaining.TotalSeconds);
        int hours = total / 3600, minutes = total % 3600 / 60, seconds = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }
}
