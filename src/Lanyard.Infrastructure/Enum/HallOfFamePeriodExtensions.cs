namespace Lanyard.Infrastructure.Enum;

public static class HallOfFamePeriodExtensions
{
    /// <summary>
    /// Resolves a period to the inclusive UTC lower bound of its window, or null for
    /// <see cref="HallOfFamePeriod.AllTime"/>.
    /// </summary>
    /// <remarks>
    /// The windows start at midnight at the venue (RotaTime), not on the server, which runs in UTC:
    /// on its clock a leaderboard would start again at 1am all through British Summer Time.
    ///
    /// Deliberately a pure function of <paramref name="utcNow"/> rather than reading the clock
    /// itself, so boundary behaviour is unit-testable without sleeping.
    /// </remarks>
    public static DateTime? ToUtcLowerBound(this HallOfFamePeriod period, DateTime utcNow)
    {
        DateOnly today = RotaTime.Today(utcNow);

        return period switch
        {
            HallOfFamePeriod.Today => RotaTime.StartOfDayUtc(today),
            HallOfFamePeriod.ThisWeek => RotaTime.StartOfDayUtc(RotaTime.GetWeekStart(today)),
            HallOfFamePeriod.ThisMonth => RotaTime.StartOfDayUtc(new DateOnly(today.Year, today.Month, 1)),
            _ => null
        };
    }

    /// <summary>How long until midnight at the venue, which is when any of the windows can start again.</summary>
    public static TimeSpan UntilNextRollover(DateTime utcNow) =>
        RotaTime.StartOfDayUtc(RotaTime.Today(utcNow).AddDays(1)) - utcNow;
}
