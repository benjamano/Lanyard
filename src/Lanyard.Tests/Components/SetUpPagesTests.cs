using System.Reflection;
using Lanyard.App.Components.Layout.Staff.Shell;
using Lanyard.Application.Services.Features;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The pages behind Rota's, Bookings' and People's Settings links: still found by search, tabs and the breadcrumb,
// and never offered to someone who couldn't open them.
[TestClass]
public class SetUpPagesTests
{
    private static readonly IReadOnlySet<CompanyFeature> None = new HashSet<CompanyFeature>();

    private static ShellNavState CreateState()
    {
        ShellNavState state = new();
        state.SetNavigation(
        [
            new NavSection("Management",
            [
                new NavItem("Rota", "group:rota", "calendar-clock", Children:
                [
                    new NavItem("Rota builder", "/manage/rota", "calendar", NavLinkMatch.All),
                    new NavItem("Time off requests", "/manage/rota/time-off", "calendar", NavLinkMatch.All, Count: 2),
                    new NavItem("Checklists today", "/manage/checklists/today", "calendar"),
                    SetUpPages.Rota(None)
                ]),
                new NavItem("People", "group:people", "users", Children: [SetUpPages.People(None)])
            ])
        ], "Emma Taylor", "Manager");

        return state;
    }

    private static string Names(NavItem setUp) => string.Join(", ", setUp.Contents!.Select(x => x.Label));

    [TestMethod]
    public void Rota_ListsItsSetUpPages()
    {
        Assert.AreEqual("Staff, Positions, Shift templates, Checklists, Holidays, Time off types, Clock-in terminals, General", Names(SetUpPages.Rota(None)));
    }

    [TestMethod]
    public void People_ListsItsSetUpPages()
    {
        Assert.AreEqual("Roles, Staff set-up, Onboarding, Staff document types", Names(SetUpPages.People(None)));
    }

    [TestMethod]
    public void Bookings_ListsBothPagesForAnAdmin_AndGoesStraightToAManagersOne()
    {
        Assert.AreEqual("Booking import, Party settings", Names(SetUpPages.Bookings(isAdmin: true)));

        NavItem manager = SetUpPages.Bookings(isAdmin: false);

        Assert.AreEqual("/manage/parties/settings", manager.Href);
        Assert.AreEqual("Settings", manager.Label);
        Assert.IsNull(manager.Contents);
    }

    [TestMethod]
    public void Bookings_NeverOffersAManagerThePageOnlyAdminsCanOpen()
    {
        string? roles = typeof(Program).Assembly.GetTypes()
            .Single(t => t.GetCustomAttributes<RouteAttribute>().Any(r => r.Template == "/manage/booking-import"))
            .GetCustomAttribute<AuthorizeAttribute>()?.Roles;

        Assert.AreEqual("Admin", roles, "A Manager could open it now, so their Settings link should list it too.");
    }

    [TestMethod]
    [DataRow("/manage/parties", "Parties", null)]
    [DataRow("/manage/parties/5d8a", "Parties", null)]
    [DataRow("/manage/parties/new", "Book a party", "Parties")]
    [DataRow("/party-day", "Party day", "Parties")]
    [DataRow("/manage/booking-import", "Booking import", "Bookings settings")]
    [DataRow("/manage/parties/settings", "Party settings", "Bookings settings")]
    [DataRow("/manage/bookings/set-up", "Settings", null)]
    public void Locate_KnowsWhereEachBookingsPageIs(string path, string item, string? behind)
    {
        NavItem parties = new("Parties", "/manage/parties", "party-popper", NavLinkMatch.All)
        {
            Contents = [new("Party day", "/party-day", "party-popper"), new("Book a party", "/manage/parties/new", "party-popper")]
        };

        ShellNavState state = new();
        state.SetNavigation(
        [
            new NavSection("Management",
            [
                new NavItem("Bookings", "group:bookings", "calendar-check", Children: [parties, SetUpPages.Bookings(isAdmin: true)])
            ])
        ], "Emma Taylor", "Admin");

        NavLocation? location = state.Locate(path);

        Assert.AreEqual("Bookings", location?.Group?.Label);
        Assert.AreEqual(item, location?.Item.Label);
        Assert.AreEqual(behind, location?.SetUp?.NameOnItsOwn);
    }

    [TestMethod]
    [DataRow("/manage/rota/positions", "Rota", "Positions", "Rota settings")]
    [DataRow("/manage/rota/templates/learn", "Rota", "Shift templates", "Rota settings")]
    [DataRow("/manage/rota/time-off/types", "Rota", "Time off types", "Rota settings")]
    [DataRow("/manage/checklists/5d8a", "Rota", "Checklists", "Rota settings")]
    [DataRow("/manage/roles", "People", "Roles", "People settings")]
    [DataRow("/manage/rota/set-up", "Rota", "Settings", null)]
    [DataRow("/manage/people/set-up", "People", "Settings", null)]
    [DataRow("/manage/rota/time-off", "Rota", "Time off requests", null)]
    [DataRow("/manage/checklists/today", "Rota", "Checklists today", null)]
    public void Locate_KnowsWhichSetUpLinkAPageIsBehind(string path, string group, string item, string? setUp)
    {
        NavLocation? location = CreateState().Locate(path);

        Assert.AreEqual(group, location?.Group?.Label);
        Assert.AreEqual(item, location?.Item.Label);
        Assert.AreEqual(setUp, location?.SetUp?.FullName);
    }

    // The menu's "Rota settings" is the list; the page that used to have the name is "General" in it.
    [TestMethod]
    public void PagesStandingAlone_HaveNamesOfTheirOwn()
    {
        List<NavItem> links = CreateState().AllLinks().Select(x => x.Item).ToList();

        Assert.AreEqual("Rota settings", links.Single(x => x.Href == "/manage/rota/set-up").NameOnItsOwn);
        Assert.AreEqual("General rota settings", links.Single(x => x.Href == "/manage/rota/settings").NameOnItsOwn);
        Assert.AreEqual(links.Count, links.Select(x => x.NameOnItsOwn).Distinct().Count());
    }

    // The menu can't show a count for a page it doesn't list.
    [TestMethod]
    public void NothingBehindSetUp_HasACount()
    {
        Assert.IsTrue(All(None).All(x => x.Count == 0));
    }

    // Everyone who sees a Settings link is a manager or an admin. Each page has to let both in, and may
    // only need a module the list has already checked for.
    [TestMethod]
    public void EveryPage_OpensForWhoeverSeesTheLink()
    {
        Dictionary<string, Type> pages = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>().Select(r => (r.Template, Type: t)))
            .ToDictionary(x => x.Template, x => x.Type, StringComparer.OrdinalIgnoreCase);

        List<string> problems = [];

        foreach (CompanyFeature? off in Enum.GetValues<CompanyFeature>().Cast<CompanyFeature?>().Prepend(null))
        {
            HashSet<CompanyFeature> hidden = off is CompanyFeature feature ? [feature] : [];

            foreach (NavItem item in All(hidden))
            {
                Type page = pages[item.Href];
                string? roles = page.GetCustomAttribute<AuthorizeAttribute>()?.Roles;

                if (roles is null || !roles.Contains("Admin") || !roles.Contains("Manager"))
                {
                    problems.Add($"{item.Href} is for '{roles}'");
                }

                if (page.GetCustomAttribute<RequiresFeatureAttribute>()?.Feature is CompanyFeature needed && hidden.Contains(needed))
                {
                    problems.Add($"{item.Href} is listed with {needed} switched off");
                }
            }
        }

        Assert.AreEqual(0, problems.Count, string.Join('\n', problems.Distinct()));
    }

    // Rota's link is only in the menu at a location with staff scheduling, and its page needs it too.
    private static IEnumerable<NavItem> All(IReadOnlySet<CompanyFeature> hidden)
    {
        NavItem people = SetUpPages.People(hidden);
        IEnumerable<NavItem> items = people.Contents!.Append(people);

        if (!hidden.Contains(CompanyFeature.StaffScheduling))
        {
            NavItem rota = SetUpPages.Rota(hidden);
            items = items.Concat(rota.Contents!).Append(rota);
        }

        return items;
    }
}
