using Lanyard.App.Components.Rota;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Components;

[TestClass]
public class RotaDayScaleTests
{
    private static readonly DateOnly Saturday = new(2027, 1, 9);

    private static Shift At(double start, double end, DateOnly? day = null)
    {
        DateOnly date = day ?? Saturday;

        return new Shift
        {
            Id = Guid.NewGuid(),
            LocationId = 1,
            StartUtc = RotaTime.ToUtc(date, TimeOnly.FromTimeSpan(TimeSpan.FromHours(start))),
            EndUtc = RotaTime.ToUtc(date.AddDays(end >= 24 ? 1 : 0), TimeOnly.FromTimeSpan(TimeSpan.FromHours(end % 24))),
            CreateByUserId = "manager"
        };
    }

    [TestMethod]
    public void For_CoversEveryShiftInWholeHours()
    {
        Assert.AreEqual(new RotaDayScale(9, 22), RotaDayScale.For([At(9.5, 15), At(16, 21.5)]));
    }

    [TestMethod]
    public void For_NoShifts_IsAnOrdinaryDay()
    {
        Assert.AreEqual(8, RotaDayScale.For([]).Span);
    }

    [TestMethod]
    public void For_OneShortShift_StillCoversEightHours()
    {
        Assert.AreEqual(new RotaDayScale(10, 18), RotaDayScale.For([At(10, 12)]));
        Assert.AreEqual(new RotaDayScale(16, 24), RotaDayScale.For([At(21, 23)]));
    }

    [TestMethod]
    public void For_OneShortShiftPastMidnight_StillReachesItsEnd()
    {
        Assert.AreEqual(new RotaDayScale(17, 25), RotaDayScale.For([At(20, 25)]));
    }

    [TestMethod]
    public void Hours_PastMidnight_CountOnFromTheShiftsOwnDay()
    {
        Shift late = At(18, 25.5);

        Assert.AreEqual((18d, 25.5d), RotaDayScale.Hours(late));
        Assert.AreEqual(26, RotaDayScale.For([late]).To);
    }

    // 28 March 2027: the clocks go forward at 01:00, so 10:00 is 09:00 UTC.
    [TestMethod]
    public void Hours_AreVenueTime()
    {
        Assert.AreEqual((10d, 16d), RotaDayScale.Hours(At(10, 16, new DateOnly(2027, 3, 28))));
    }

    [TestMethod]
    public void LeftAndWidth_AreSharesOfTheSpan()
    {
        RotaDayScale scale = new(10, 20);

        Assert.AreEqual(20, scale.Left(12), 0.001);
        Assert.AreEqual(40, scale.Width(At(12, 16)), 0.001);
    }

    [TestMethod]
    public void Ticks_FitAPhoneAndMissTheEdges()
    {
        CollectionAssert.AreEqual(new[] { 10, 12, 14, 16, 18, 20 }, new RotaDayScale(9, 22).Ticks.ToArray());
        CollectionAssert.AreEqual(new[] { 12, 16, 20, 24 }, new RotaDayScale(6, 28).Ticks.Where(x => x > 8).ToArray());
        Assert.AreEqual("00", RotaDayScale.TickLabel(24));
        CollectionAssert.AreEqual(new[] { 9, 10, 11, 12 }, new RotaDayScale(9, 13).Hourly.ToArray());
    }

    [TestMethod]
    public void Lines_OverlappingShiftsAreApart_AndOthersShare()
    {
        Shift first = At(10, 14);
        Shift overlapping = At(12, 16);
        Shift after = At(14, 18);

        IReadOnlyList<(Shift Shift, int Line)> lines = RotaDayScale.Lines([after, overlapping, first]);

        Assert.AreEqual(0, lines.Single(x => x.Shift == first).Line);
        Assert.AreEqual(1, lines.Single(x => x.Shift == overlapping).Line);
        Assert.AreEqual(0, lines.Single(x => x.Shift == after).Line);
    }
}
