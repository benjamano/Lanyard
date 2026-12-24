using Lanyard.App;

namespace Lanyard.Tests.Extensions;

[TestClass]
public class ToastTimingTests
{
    [TestMethod]
    [DataRow("Saved.", false, 5)]
    [DataRow("Riverside arena PC is offline, so it can't play anything right now.", false, 8)]
    [DataRow("Couldn't save.", true, 10)]
    [DataRow(null, false, 5)]
    public void Lifetime_IsLongEnoughToReadTheMessage(string? message, bool isError, int expectedSeconds)
    {
        Assert.AreEqual(TimeSpan.FromSeconds(expectedSeconds), ToastTiming.Lifetime(message, isError));
    }

    [TestMethod]
    public void Lifetime_NeverGoesOverTwelveSeconds()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(12), ToastTiming.Lifetime(new string('x', 400), isError: true));
    }
}
