using Lanyard.App.Components.UI;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// What LyLeaveGuard goes by: a move it lets through without asking must be one that loses nothing.
[TestClass]
public class SectionAddressTests
{
    private static Uri At(string address) => new($"https://lanyard.example.com{address}");

    [TestMethod]
    [DataRow("/manage/booking-import", "/manage/booking-import?section=rooms")]
    [DataRow("/manage/booking-import?section=rooms&location=2", "/manage/booking-import?location=2&section=runs")]
    [DataRow("/manage/users/1?tab=rota", "/manage/users/1")]
    [DataRow("/help/rota?topic=setup", "/help/rota?topic=overview")]
    [DataRow("/rota", "/rota/time-off")]
    [DataRow("/rota/hours", "/rota/open")]
    public void AnotherSectionOfTheSamePage_IsNotLeaving(string from, string to) =>
        Assert.IsTrue(SectionAddress.IsOnlyAnotherSection(At(from), At(to)));

    [TestMethod]
    [DataRow("/manage/booking-import?section=rooms", "/manage/booking-import?section=rooms", DisplayName = "A refresh")]
    [DataRow("/manage/booking-import?location=1&section=rooms", "/manage/booking-import?location=2&section=rooms")]
    [DataRow("/manage/booking-import?location=2&section=rooms", "/manage/booking-import?section=rooms")]
    [DataRow("/manage/users/1?tab=rota", "/manage/users/2?tab=rota")]
    [DataRow("/manage/users/1?tab=rota", "/manage/users")]
    [DataRow("/rota/open", "/rota/terminal")]
    [DataRow("/manage/rota?view=day", "/manage/rota?view=month")]
    public void AnythingElse_Is(string from, string to) =>
        Assert.IsFalse(SectionAddress.IsOnlyAnotherSection(At(from), At(to)));
}
