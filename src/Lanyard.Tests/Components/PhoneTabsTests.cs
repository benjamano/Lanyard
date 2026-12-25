using Lanyard.App.Components.Layout.Staff.Shell;
using Lanyard.Infrastructure.Enum;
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
    public void AChosenPageThatHasLeftTheMenu_GivesItsPlaceToOneOfTheUsualFour()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/manage/rota", "/chat"], StaffLinks);

        Assert.AreEqual("Chat /chat, Home /", Bar(tabs));
    }

    [TestMethod]
    public void TabsChosenBySomeoneElseOnThisPhone_AreFilledUpFromTheUsualFour()
    {
        // A manager's choice, read by a staff member who has only Home and Chat of it.
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/", "/manage/rota", "/manage/timesheets", "/chat"], StaffLinks);

        Assert.AreEqual("Home /, Chat /chat, Shifts /rota, Training /training", Bar(tabs));
    }

    [TestMethod]
    public void FewerThanFourChosen_AndAllStillThere_StayAsTheyAre()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/checklists", "/chat"], StaffLinks);

        Assert.AreEqual("Checklists /checklists, Chat /chat", Bar(tabs));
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
    [DataRow("/manage/rota", "/manage/rota", "/manage/rota")]
    [DataRow("/manage/rota/time-off", "/manage/rota/time-off", null)]
    [DataRow("/manage/rota/4", "/manage/rota", "/manage/rota")]
    [DataRow("/chat/12", "/chat", "/chat")]
    [DataRow("/manage/rota/settings", "/manage/rota/settings", null)]
    public void Current_GoesByTheMenusOwnCurrentLink_WhenItHasOne(string path, string menuHref, string? expected)
    {
        // Rota is a tab; Time off requests and the general settings, which sit under its address, are not.
        IReadOnlyList<NavItem> links =
        [
            new("Rota", "/manage/rota", "calendar-range", NavLinkMatch.All),
            new("Time off requests", "/manage/rota/time-off", "calendar-off"),
            new("Chat", "/chat", "messages-square"),
        ];
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/", "/manage/rota", "/chat"], links);

        Assert.AreEqual(expected, PhoneTabs.Current(tabs, path, menuHref)?.Href);
    }

    // Time off has its own link in the menu but is a section of My shifts, so the Shifts tab stays
    // lit there. Someone who gave Time off a tab of its own gets that one.
    [TestMethod]
    [DataRow("/|/rota|/chat", "/rota")]
    [DataRow("/|/rota|/rota/time-off|/chat", "/rota/time-off")]
    [DataRow("/|/chat", null)]
    public void Current_TimeOff_IsPartOfMyShifts_UnlessItHasItsOwnTab(string cookie, string? expected)
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(PhoneTabs.Parse(cookie), StaffLinks);

        Assert.AreEqual(expected, PhoneTabs.Current(tabs, "/rota/time-off", "/rota/time-off")?.Href);
    }

    // Someone gave Positions a tab before it moved behind Rota's Settings link.
    [TestMethod]
    public void AChosenPageThatMovedBehindSetUp_KeepsItsTab()
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(["/", "/manage/rota/positions", "/manage/rota/set-up", "/chat"], ManagerLinks());

        Assert.AreEqual("Home /, Positions /manage/rota/positions, Rota settings /manage/rota/set-up, Chat /chat", Bar(tabs));
    }

    [TestMethod]
    [DataRow("/|/manage/rota/set-up", "/manage/rota/set-up")]
    [DataRow("/|/manage/rota/set-up|/manage/rota/positions", "/manage/rota/positions")]
    [DataRow("/|/chat", null)]
    public void Current_APageBehindSetUp_LightsItsOwnTab_OrSetUps(string cookie, string? expected)
    {
        IReadOnlyList<NavItem> tabs = PhoneTabs.Resolve(PhoneTabs.Parse(cookie), ManagerLinks());

        Assert.AreEqual(expected, PhoneTabs.Current(tabs, "/manage/rota/positions", "/manage/rota/positions", "/manage/rota/set-up")?.Href);
    }

    private static List<NavItem> ManagerLinks()
    {
        ShellNavState state = new();
        state.SetNavigation([new("Management", [.. StaffLinks, new("Rota", "group:rota", "calendar", Children: [SetUpPages.Rota(new HashSet<CompanyFeature>())])])], null, null);
        return state.AllLinks().Select(x => x.Item).ToList();
    }

    [TestMethod]
    public void Choices_AreHomeThenTheMenu_EachAddressOnce()
    {
        // Announcements is in two menu groups' definitions; if both ever show, it is one choice.
        IReadOnlyList<NavItem> twice = [.. StaffLinks, new("Announcements", "/manage/announcements", "megaphone"), new("Announcements", "/manage/announcements/", "megaphone")];

        IReadOnlyList<NavItem> choices = PhoneTabs.Choices(twice);

        Assert.AreEqual(StaffLinks.Count + 1, choices.Count);
        Assert.AreEqual("/", choices[0].Href);
        Assert.AreEqual(1, choices.Count(x => x.Href == "/"));
        Assert.AreEqual(1, choices.Count(x => x.Label == "Announcements"));
    }
}
