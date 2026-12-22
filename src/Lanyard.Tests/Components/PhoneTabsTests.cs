using Lanyard.App.Components.Layout.Staff.Shell;
using Microsoft.AspNetCore.Components.Routing;

namespace Lanyard.Tests.Components;

// Which pages the phone's bottom bar holds: the usual four, or the ones chosen on this phone and
// kept in the lanyard.tabs cookie. The cookie is typed by nobody but can be edited by anybody, and
// the menu behind it changes with the person's role and the location's modules.
[TestClass]
public class PhoneTabsTests
{
    private static readonly IReadOnlyList<NavItem> StaffLinks =
    [
        new("Home", "/", "house", NavLinkMatch.All),
        new("Chat", "/chat", "messages-square", Count: 3, CountLabel: "3 unread messages"),
        new("My shifts", "/rota", "calendar"),
        new("Time off", "/rota/time-off", "calendar-off"),
        new("My training", "/training", "graduation-cap"),
        new("Checklists", "/checklists", "list-checks"),
    ];

    private static string Bar(IReadOnlyList<NavItem> tabs) => string.Join(", ", tabs.Select(x => $"{x.Label} {x.Href}"));

    [TestMethod]
    public void NothingChosen_GivesTheUsualFour()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(null, StaffLinks);

        Assert.AreEqual("Home /, Shifts /rota, Training /training, Chat /chat", Bar(tabs));
    }

    [TestMethod]
    public void TheUsualFour_LeaveOutWhatTheLocationDoesNotHave()
    {
        IReadOnlyList<NavItem> withoutTraining = StaffLinks.Where(x => x.Href != "/training").ToList();

        Assert.AreEqual("Home /, Shifts /rota, Chat /chat", Bar(PhoneTabs.Resolve(null, withoutTraining)));
    }

    [TestMethod]
    public void Chosen_ComeInTheOrderChosen_WithShortNames_AndTheirCounts()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/checklists", "/chat", "/", "/training"], StaffLinks);

        Assert.AreEqual("Checklists /checklists, Chat /chat, Home /, Training /training", Bar(tabs));
        Assert.AreEqual(3, tabs[1].Count);
    }

    [TestMethod]
    public void AChosenPageThatHasLeftTheMenu_IsLeftOut()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/manage/rota", "/chat"], StaffLinks);

        Assert.AreEqual("Chat /chat", Bar(tabs));
    }

    [TestMethod]
    public void WhenNoChosenPageIsLeft_TheUsualFourComeBack()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/manage/rota", "/manage/users"], StaffLinks);

        Assert.AreEqual("Home /, Shifts /rota, Training /training, Chat /chat", Bar(tabs));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("|||")]
    [DataRow("https://example.com|//example.com|javascript:alert(1)")]
    [DataRow("/rota?x=<script>")]
    public void Parse_TakesNothingFromACookieWithNoPagesInIt(string? cookie)
    {
        Assert.IsNull(PhoneTabs.Parse(cookie));
    }

    [TestMethod]
    public void Parse_KeepsFourPagesAtMost_OnceEach_AndOnlyPages()
    {
        IReadOnlyList<string>? hrefs = PhoneTabs.Parse("/rota|/ROTA/|//evil|/chat| /training |/checklists|/files|/help");

        CollectionAssert.AreEqual(new[] { "/rota", "/chat", "/training", "/checklists" }, hrefs!.ToArray());
    }

    [TestMethod]
    public void Format_AndParse_AgreeWithEachOther()
    {
        string[] chosen = ["/", "/rota", "/manage/rota/time-off", "/chat"];

        string cookie = PhoneTabs.Format(chosen);

        Assert.AreEqual("/|/rota|/manage/rota/time-off|/chat", cookie);
        CollectionAssert.AreEqual(chosen, PhoneTabs.Parse(cookie)!.ToArray());
    }

    [TestMethod]
    [DataRow("/rota", "/rota")]
    [DataRow("/rota/open", "/rota")]
    [DataRow("/rota/time-off", "/rota/time-off")]
    [DataRow("/rota/time-off/", "/rota/time-off")]
    [DataRow("/", "/")]
    [DataRow("/training/course/4", null)]
    [DataRow("/rotation", null)]
    public void Current_IsTheLongestTabThePageSitsUnder(string path, string? expected)
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/", "/rota", "/rota/time-off", "/chat"], StaffLinks);

        Assert.AreEqual(expected, PhoneTabs.Current(tabs, path)?.Href);
    }

    [TestMethod]
    public void Choices_AreHomeThenTheMenu_WithHomeOnce()
    {
        IReadOnlyList<NavItem> choices = PhoneTabs.Choices(StaffLinks);

        Assert.AreEqual(StaffLinks.Count, choices.Count);
        Assert.AreEqual("/", choices[0].Href);
        Assert.AreEqual(1, choices.Count(x => x.Href == "/"));
    }
}
