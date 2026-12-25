using Lanyard.Shared.Kiosk;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Kiosk;

[TestClass]
public class ShowInFrontRuleTests
{
    private static readonly TimeSpan OpenForAnHour = TimeSpan.FromHours(1);

    [TestMethod]
    public void AFullScreenShow_IsInFront_WhenNobodyHasTouchedThePcSinceItOpened()
    {
        // A kiosk that started by itself: the last input was before the show opened, or never.
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: TimeSpan.FromDays(3)));
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: OpenForAnHour));
    }

    [TestMethod]
    public void AShowThatHasJustOpened_IsInFront_EvenIfSomebodyStartedItByHand()
    {
        // The double-click that started the kiosk was a few seconds before its show opened.
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, sinceShowOpened: TimeSpan.Zero, sinceLastInput: TimeSpan.FromSeconds(4)));
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, sinceShowOpened: TimeSpan.FromSeconds(30), sinceLastInput: TimeSpan.FromSeconds(34)));
    }

    [TestMethod]
    public void WhileSomebodyIsUsingThePc_TheShowStepsBack()
    {
        Assert.IsFalse(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: TimeSpan.Zero));
        Assert.IsFalse(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: TimeSpan.FromSeconds(45)));
        Assert.IsFalse(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: ShowInFrontRule.InUseFor - TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public void OnceThePcHasBeenLeftAlone_TheShowComesBackInFront()
    {
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: ShowInFrontRule.InUseFor));
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: TimeSpan.FromMinutes(20)));
    }

    [TestMethod]
    public void AShowInAWindow_IsLeftWhereverItIsPut()
    {
        Assert.IsFalse(ShowInFrontRule.KeepInFront(isFullScreen: false, OpenForAnHour, sinceLastInput: TimeSpan.FromDays(3)));
        Assert.IsFalse(ShowInFrontRule.KeepInFront(isFullScreen: false, sinceShowOpened: TimeSpan.Zero, sinceLastInput: null));
    }

    [TestMethod]
    public void WhenWindowsCannotSayWhenThePcWasLastUsed_TheShowIsInFront()
    {
        Assert.IsTrue(ShowInFrontRule.KeepInFront(isFullScreen: true, OpenForAnHour, sinceLastInput: null));
    }
}
