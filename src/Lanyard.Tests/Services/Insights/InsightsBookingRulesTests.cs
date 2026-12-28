using Lanyard.Application.Services.Insights;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Insights;

[TestClass]
public class InsightsBookingRulesTests
{
    // Four weeks, from a Saturday to a Friday.
    private static readonly DateOnly From = new(2027, 1, 16);
    private static readonly DateOnly To = new(2027, 2, 12);
    private static readonly DateOnly LongAgo = new(2026, 1, 1);
    private static readonly DateTime Now = new(2027, 2, 13, 9, 0, 0, DateTimeKind.Utc);

    private static DateTime At(DateOnly day, int hour = 14, int minute = 30) => RotaTime.ToUtc(day, new TimeOnly(hour, minute));
    private static PartyMadeFact Made(DateOnly on, int daysAhead) => new(At(on), At(on.AddDays(daysAhead), 11));
    private static SessionSalesFact Sale(DateOnly on, decimal? takings = 100, int people = 150, int? places = 300, int hour = 14) => new(At(on, hour), takings, people, places);

    private static InsightsBookings Calculate(IReadOnlyList<PartyMadeFact> parties, IReadOnlyList<SessionSalesFact> sessions, DateOnly? parties1 = null, DateOnly? takings = null, DateOnly? places = null, DateOnly? to = null) =>
        InsightsBookingRules.Calculate(From, to ?? To, parties, sessions, new BookingsKnownFrom(parties1 ?? LongAgo, takings ?? LongAgo, places ?? LongAgo), Now);

    [TestMethod]
    public void PartiesMade_CountInTheWeekTheyWereBooked_AgainstTheWeeksBefore()
    {
        InsightsWeekly made = Calculate([Made(From, 30), Made(From.AddDays(6), 200), Made(From.AddDays(7), 3), Made(From.AddDays(-1), 60), Made(To.AddDays(1), 60)], []).PartiesMade!;

        Assert.AreEqual((3m, (decimal?)1m, (DateOnly?)null), (made.Total, made.Before, made.Since));
        CollectionAssert.AreEqual(new decimal[] { 2, 1, 0, 0 }, made.Weeks.Select(x => x.Value).ToList());
        Assert.AreEqual((From, From.AddDays(6)), (made.Weeks[0].From, made.Weeks[0].To));
    }

    // Lanyard only has parties from when the import began, so an earlier week would look quieter than it was.
    [TestMethod]
    public void KnownPartWayThrough_StartsThereAndComparesNothing()
    {
        DateOnly known = From.AddDays(9);
        InsightsBookings bookings = Calculate([Made(From, 100), Made(known, 20)], [], parties1: known);

        Assert.AreEqual((1m, (decimal?)null, (DateOnly?)known), (bookings.PartiesMade!.Total, bookings.PartiesMade.Before, bookings.PartiesMade.Since));
        CollectionAssert.AreEqual(new[] { known, From.AddDays(14), From.AddDays(21) }, bookings.PartiesMade.Weeks.Select(x => x.From).ToList());
        Assert.AreEqual(1, bookings.LeadTimes!.Bands.Sum(x => x.Parties), "Both cards count the same bookings.");
    }

    // From is a Saturday, so with nothing on until Thursday no days are missing.
    [TestMethod]
    public void KnownAFewDaysIn_IsTheWholePeriod_OnlyWhenNothingIsOnInThoseDays()
    {
        DateOnly thursday = From.AddDays(5);

        Assert.IsNull(Calculate([], [Sale(thursday)], takings: thursday).Takings!.Since);
        Assert.AreEqual(thursday, Calculate([], [Sale(thursday), Sale(From.AddDays(7))], takings: thursday).Takings!.Since);
    }

    [TestMethod]
    public void Unknown_IsCounted_AndStopsTheComparisonWhenItsMoreThanAFew()
    {
        List<PartyMadeFact> parties = [.. Enumerable.Range(0, 20).Select(x => Made(From.AddDays(x), 30)), Made(From.AddDays(-3), 30), new(null, At(To.AddDays(9)))];
        InsightsWeekly few = Calculate(parties, []).PartiesMade!;
        InsightsWeekly many = Calculate([.. parties, new(null, At(To))], []).PartiesMade!;

        Assert.AreEqual((20m, (decimal?)1m, 1), (few.Total, few.Before, few.Unknown));
        Assert.AreEqual((20m, (decimal?)null, 2), (many.Total, many.Before, many.Unknown));
    }

    [TestMethod]
    public void EndingToday_ComparesNothing() =>
        Assert.IsNull(InsightsBookingRules.Calculate(From.AddDays(1), To.AddDays(1), [], [Sale(To), Sale(From.AddDays(-5))], new BookingsKnownFrom(LongAgo, LongAgo, LongAgo), Now).Takings!.Before);

    [TestMethod]
    [DataRow(0, "Under 2 weeks")]
    [DataRow(13, "Under 2 weeks")]
    [DataRow(14, "2 to 4 weeks")]
    [DataRow(28, "1 to 2 months")]
    [DataRow(61, "2 to 3 months")]
    [DataRow(92, "Over 3 months")]
    [DataRow(-1, "Under 2 weeks")]
    public void LeadTimes_AreSortedIntoBands(int daysAhead, string expected) =>
        Assert.AreEqual(expected, Calculate([Made(From, daysAhead)], []).LeadTimes!.Bands.Single(x => x.Parties == 1).Label);

    [TestMethod]
    public void LeadTimes_GiveTheMiddleOne() =>
        Assert.AreEqual(35, Calculate([Made(From, 2), Made(From, 35), Made(From, 300)], []).LeadTimes!.MedianDays);

    [TestMethod]
    public void Takings_CountInTheWeekOfTheSession_AndLeaveOutTheUnknown()
    {
        InsightsWeekly takings = Calculate([], [Sale(From, 120.5m), Sale(From.AddDays(1), 30), Sale(From.AddDays(7), null), Sale(From.AddDays(8), null, people: 0), Sale(To, 10)]).Takings!;

        Assert.AreEqual((160.5m, 1), (takings.Total, takings.Unknown));
        CollectionAssert.AreEqual(new[] { 150.5m, 0, 0, 10 }, takings.Weeks.Select(x => x.Value).ToList());
    }

    [TestMethod]
    public void Fullness_AveragesEachWeekdayAndTime_FullestFirst()
    {
        InsightsFullness fullness = Calculate([],
        [
            Sale(From, people: 300), Sale(From.AddDays(7), people: 150), Sale(From, people: 30, hour: 10),
            Sale(From.AddDays(1), places: null), Sale(From.AddDays(-7), people: 0)
        ]).Fullness!;

        Assert.AreEqual(2, fullness.Times.Count);
        Assert.AreEqual(new InsightsFullTime(DayOfWeek.Saturday, new TimeOnly(14, 30), 2, 75), fullness.Times[0]);
        Assert.AreEqual((new TimeOnly(10, 30), 10m), (fullness.Times[1].Start, fullness.Times[1].Percent));
    }

    [TestMethod]
    public void NothingKnown_ShowsNothing()
    {
        InsightsBookings bookings = InsightsBookingRules.Calculate(From, To, [Made(From, 3)], [Sale(From)], new BookingsKnownFrom(null, null, null), Now);

        Assert.IsFalse(bookings.HasAny);
        Assert.IsFalse(Calculate([], []).HasAny);
    }
}
