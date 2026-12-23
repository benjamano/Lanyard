using Lanyard.App.Components.Dashboards.Widgets;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.WhatsOn;

// Which parties the "What's on today" widget lists, and which one it scrolls to.
[TestClass]
public class WhatsOnTodayWidgetWindowTests
{
    private static readonly DateTime Day = new(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

    private static WhatsOnItem Party(string title, int startHour, int endHour, bool cancelled = false) => new()
    {
        Kind = WhatsOnKind.Party,
        Id = Guid.NewGuid(),
        Title = title,
        StartUtc = Day.AddHours(startHour),
        EndUtc = Day.AddHours(endHour),
        IsCancelled = cancelled
    };

    [TestMethod]
    public void BeforeAnythingStarts_AnchorsOnTheFirstParty()
    {
        List<WhatsOnItem> items = [Party("A", 15, 17), Party("B", 16, 18)];

        RenderWhatsOnTodayWidget.ListWindow window = RenderWhatsOnTodayWidget.PickWindow(items, Day.AddHours(10), 5);

        Assert.AreEqual(items[0].Id, window.AnchorId);
        Assert.HasCount(2, window.Items);
        Assert.AreEqual(0, window.Hidden);
    }

    [TestMethod]
    public void WithOverlappingParties_AnchorsOnTheMostRecentlyStarted()
    {
        List<WhatsOnItem> items = [Party("A", 15, 18), Party("B", 15, 18), Party("C", 16, 19), Party("D", 18, 20)];

        RenderWhatsOnTodayWidget.ListWindow window = RenderWhatsOnTodayWidget.PickWindow(items, Day.AddHours(17), 5);

        Assert.AreEqual(items[2].Id, window.AnchorId);
        Assert.HasCount(4, window.Items);
    }

    [TestMethod]
    public void PartiesStartingTogether_AnchorsOnTheFirstOfThem()
    {
        List<WhatsOnItem> items = [Party("A", 14, 18), Party("B", 15, 18), Party("C", 15, 18), Party("D", 18, 20)];

        RenderWhatsOnTodayWidget.ListWindow window = RenderWhatsOnTodayWidget.PickWindow(items, Day.AddHours(16), 5);

        Assert.AreEqual(items[1].Id, window.AnchorId);
    }

    [TestMethod]
    public void FinishedAndCancelledParties_AreLeftOut()
    {
        List<WhatsOnItem> items = [Party("Done", 12, 14), Party("Cancelled", 17, 19, cancelled: true), Party("Next", 18, 20)];

        RenderWhatsOnTodayWidget.ListWindow window = RenderWhatsOnTodayWidget.PickWindow(items, Day.AddHours(15), 5);

        Assert.HasCount(1, window.Items);
        Assert.AreEqual(items[2].Id, window.AnchorId);
    }

    [TestMethod]
    public void MaxItems_CountsFromTheAnchor_SoWhatsNextIsNeverCutOff()
    {
        List<WhatsOnItem> items =
            [Party("A", 14, 19), Party("B", 15, 19), Party("C", 16, 19), Party("D", 18, 20), Party("E", 19, 21)];

        RenderWhatsOnTodayWidget.ListWindow window = RenderWhatsOnTodayWidget.PickWindow(items, Day.AddHours(17), 2);

        Assert.AreEqual(items[2].Id, window.AnchorId);
        CollectionAssert.AreEqual(items.Take(4).Select(x => x.Id).ToList(), window.Items.Select(x => x.Id).ToList());
        Assert.AreEqual(1, window.Hidden);
    }

    [TestMethod]
    public void NothingLeft_ReturnsAnEmptyWindow()
    {
        RenderWhatsOnTodayWidget.ListWindow window =
            RenderWhatsOnTodayWidget.PickWindow([Party("Done", 12, 14)], Day.AddHours(15), 5);

        Assert.IsEmpty(window.Items);
        Assert.IsNull(window.AnchorId);
    }
}
