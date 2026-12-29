using Lanyard.App.Components.WhatsOn;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

[TestClass]
public class SessionTotalsTests
{
    private static WhatsOnSession Session(int bookings, int children, int? adults) =>
        new(Guid.NewGuid(), "Open play", DateTime.UnixEpoch, DateTime.UnixEpoch.AddHours(2), bookings, children, adults, 100);

    [TestMethod]
    public void AddsUpEverybody()
    {
        SessionTotals totals = SessionTotals.Of([Session(3, 5, 4), Session(2, 3, 2)]);

        Assert.AreEqual(new SessionTotals(8, 6, 5), totals);
        Assert.AreEqual(14, totals.Booked);
        Assert.AreEqual("booked", totals.Noun);
    }

    [TestMethod]
    public void WithoutSomeOfTheAdults_CountsTheChildrenAndSaysSo()
    {
        SessionTotals totals = SessionTotals.Of([Session(3, 5, 4), Session(2, 3, null)]);

        Assert.AreEqual(8, totals.Booked);
        Assert.AreEqual("children booked", totals.Noun);
        Assert.AreEqual("child booked", SessionTotals.Of([Session(1, 1, null)]).Noun);
    }

    // Nobody booked says nothing about the adults, so it mustn't turn the rest into children only.
    [TestMethod]
    public void AnEmptySession_ChangesNothing()
    {
        Assert.AreEqual(new SessionTotals(5, 4, 3), SessionTotals.Of([Session(3, 5, 4), Session(0, 0, null)]));
        Assert.AreEqual(0, SessionTotals.Of([]).Booked);
    }
}
