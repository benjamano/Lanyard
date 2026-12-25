using Lanyard.App.Components.Layout.Staff.Shell;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The sidebar, breadcrumb, search and phone tab bar all work out "where am I?" from here.
[TestClass]
public class ShellNavStateTests
{
    private static ShellNavState CreateState()
    {
        ShellNavState state = new();
        state.SetNavigation(
        [
            new NavSection(null, [new NavItem("Home", "/", "house", NavLinkMatch.All), new NavItem("Chat", "/chat", "messages-square", Count: 4)]),
            new NavSection("My work", [new NavItem("My shifts", "/rota", "calendar", NavLinkMatch.All), new NavItem("Time off", "/rota/time-off", "calendar-off")]),
            new NavSection("Management",
            [
                new NavItem("Rota", "group:rota", "calendar-clock", Children:
                [
                    new NavItem("Rota builder", "/manage/rota", "calendar", NavLinkMatch.All),
                    new NavItem("Shift requests", "/manage/rota/requests", "calendar", NavLinkMatch.All, Count: 1),
                    new NavItem("Time off requests", "/manage/rota/time-off", "calendar", NavLinkMatch.All, Count: 2),
                    new NavItem("Time off types", "/manage/rota/time-off/types", "calendar")
                ])
            ])
        ], "Amy Clarke", "Manager");

        return state;
    }

    [TestMethod]
    [DataRow("/", "Home")]
    [DataRow("/chat/15e31f0b", "Chat")]
    [DataRow("/rota", "My shifts")]
    [DataRow("/rota/time-off", "Time off")]
    [DataRow("/rota/open", "My shifts")]
    [DataRow("/manage/rota", "Rota builder")]
    [DataRow("/manage/rota/time-off", "Time off requests")]
    [DataRow("/manage/rota/time-off/types", "Time off types")]
    [DataRow("/MANAGE/rota/?week=2026-12-07#mon", "Rota builder")]
    public void Locate_PicksTheMostSpecificLink(string path, string expected)
    {
        Assert.AreEqual(expected, CreateState().Locate(path)?.Item.Label);
    }

    [TestMethod]
    [DataRow("/help")]
    [DataRow("/manage/rotas")]
    [DataRow("/chatter")]
    public void Locate_IgnoresPagesOutsideTheMenu(string path)
    {
        Assert.IsNull(CreateState().Locate(path));
    }

    [TestMethod]
    public void Locate_ReturnsTheGroupAroundALink()
    {
        NavLocation? location = CreateState().Locate("/manage/rota/requests");

        Assert.AreEqual("Rota", location?.Group?.Label);
        Assert.AreEqual(3, location?.Group?.TotalCount);
    }

    [TestMethod]
    [DataRow("Play2Day", "Play2Day Ipswich", "Ipswich")]
    [DataRow("Play2Day", "Riverside", "Riverside")]
    [DataRow(null, "Play2Day Ipswich", "Play2Day Ipswich")]
    [DataRow("Play2Day", null, null)]
    public void SetBranding_DropsTheCompanyFromTheLocationName(string? company, string? displayName, string? expected)
    {
        ShellNavState state = new();
        state.SetBranding(company, displayName, null);

        Assert.AreEqual(expected, state.LocationName);
    }

    [TestMethod]
    public void SetSeason_TellsTheShellOnlyWhenItChanges()
    {
        ShellNavState state = CreateState();
        int changes = 0;
        state.Changed += () => changes++;

        state.SetSeason(SeasonalTheme.None);
        Assert.AreEqual(0, changes);

        state.SetSeason(SeasonalTheme.Christmas);
        state.SetSeason(SeasonalTheme.Christmas);

        Assert.AreEqual(SeasonalTheme.Christmas, state.Season);
        Assert.AreEqual(1, changes);
    }
}
