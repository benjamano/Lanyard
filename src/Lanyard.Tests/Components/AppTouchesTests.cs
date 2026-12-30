using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Lanyard.App.Components.Layout.Staff.Shell;
using Microsoft.AspNetCore.Components.Routing;

namespace Lanyard.Tests.Components;

// What the phone app shows outside the page: the number on its icon and the shortcuts under it.
// Both are read off the person's own menu, and the icons have to exist on the phone already.
[TestClass]
public partial class AppTouchesTests
{
    private static readonly IReadOnlyList<NavItem> ManagerLinks =
    [
        new("Home", "/", "house", NavLinkMatch.All),
        new("Chat", "/chat", "messages-square", Count: 3),
        new("My shifts", "/rota", "calendar"),
        new("My training", "/training", "graduation-cap"),
        new("Shift requests", "/manage/rota/requests", "calendar", NavLinkMatch.All, Count: 2),
        new("Time off requests", "/manage/rota/time-off", "calendar", NavLinkMatch.All, Count: 4),
        new("Operations alerts", "/manage/alerts", "bell", NavLinkMatch.All),
    ];

    [TestMethod]
    public void TheNumberOnTheIcon_IsEverythingTheMenuIsCounting()
    {
        Assert.AreEqual(9, AppTouches.BadgeCount(ManagerLinks));
    }

    [TestMethod]
    public void TheNumberOnTheIcon_IsNothingWhenNothingIsWaiting()
    {
        Assert.AreEqual(0, AppTouches.BadgeCount(ManagerLinks.Select(x => x with { Count = 0 })));
        Assert.AreEqual(0, AppTouches.BadgeCount([]));
    }

    [TestMethod]
    public void APageTheMenuListsTwice_IsCountedOnce()
    {
        IEnumerable<NavItem> links = [.. ManagerLinks, new("Messages", "/chat/", "messages-square", Count: 3)];

        Assert.AreEqual(9, AppTouches.BadgeCount(links));
    }

    [TestMethod]
    public void ACountBelowNothing_TakesNothingOff()
    {
        IEnumerable<NavItem> links = [.. ManagerLinks, new("Odd", "/odd", "bell", Count: -5)];

        Assert.AreEqual(9, AppTouches.BadgeCount(links));
    }

    [TestMethod]
    public void TheShortcuts_AreTheTabs_WithoutHome()
    {
        IReadOnlyList<AppShortcut> shortcuts = AppTouches.Shortcuts(PhoneTabs.Resolve(null, ManagerLinks));

        Assert.AreEqual("/rota Shifts, /training Training, /chat Chat", string.Join(", ", shortcuts.Select(x => $"{x.Id} {x.Title}")));
    }

    [TestMethod]
    public void TheShortcuts_FollowTheTabsChosenOnThisPhone()
    {
        IReadOnlyList<string> chosen = ["/manage/rota/time-off", "/", "/chat"];

        IReadOnlyList<AppShortcut> shortcuts = AppTouches.Shortcuts(PhoneTabs.Resolve(chosen, ManagerLinks));

        Assert.AreEqual("/manage/rota/time-off Time off requests, /chat Chat", string.Join(", ", shortcuts.Select(x => $"{x.Id} {x.Title}")));
    }

    [TestMethod]
    public void AShortcut_WearsItsPagesIcon_OnBothPhones()
    {
        AppShortcut chat = AppTouches.Shortcuts(PhoneTabs.Resolve(null, ManagerLinks)).Single(x => x.Id == "/chat");

        Assert.AreEqual("bubble.left.and.bubble.right", chat.IosIcon);
        Assert.AreEqual("shortcut_messages_square", chat.AndroidIcon);
    }

    [TestMethod]
    public void AnIconThePhoneDoesNotHave_IsLeftOut_AndTheShortcutStays()
    {
        AppShortcut odd = AppTouches.Shortcuts([new NavItem("Odd", "/odd", "not-an-icon")]).Single();

        Assert.AreEqual("/odd", odd.Id);
        Assert.IsNull(odd.IosIcon);
        Assert.IsNull(odd.AndroidIcon);
    }

    // ---- The icons themselves. Any page in the menu can be put on the bar, so any of the menu's
    // icons can be asked for. iPhone draws its own symbol for each; Android needs the drawing in
    // the app (src/Lanyard.Mobile/scripts/shortcut-icons.mjs makes them).

    [GeneratedRegex("\"/[^\"]*\", \"([a-z][a-z0-9-]*)\"")]
    private static partial Regex LinkIcon();

    private static string Source([CallerFilePath] string thisFile = "") => Path.Combine(Path.GetDirectoryName(thisFile)!, "../..");

    private static HashSet<string> MenuIcons()
    {
        string sidebar = File.ReadAllText(Path.Combine(Source(), "Lanyard.Server/LanyardApp/Components/Layout/Staff/Shell/AppSidebar.razor"));

        HashSet<string> icons = LinkIcon().Matches(sidebar).Select(m => m.Groups[1].Value).ToHashSet();
        icons.Add(PhoneTabs.Home.Icon);

        return icons;
    }

    [TestMethod]
    public void EveryIconInTheMenu_HasAnIPhoneSymbol()
    {
        HashSet<string> icons = MenuIcons();

        Assert.IsTrue(icons.Count > 15, "The menu's icons weren't found; has AppSidebar.razor changed shape?");

        List<string> missing = icons.Where(x => !AppTouches.IosIcons.ContainsKey(x)).Order().ToList();

        Assert.AreEqual(0, missing.Count,
            $"Menu icons with no entry in AppTouches.IosIcons: {string.Join(", ", missing)}. Add them, then run `npm run shortcut-icons` in src/Lanyard.Mobile.");
    }

    [TestMethod]
    public void EveryIconThatCanBeAskedFor_IsDrawnInTheAndroidApp()
    {
        string drawables = Path.Combine(Source(), "Lanyard.Mobile/android/app/src/main/res/drawable");

        List<string> missing = AppTouches.IosIcons.Keys
            .Select(AppTouches.AndroidIcon)
            .Where(x => !File.Exists(Path.Combine(drawables, x + ".xml")))
            .Order()
            .ToList();

        Assert.AreEqual(0, missing.Count,
            $"No drawable for: {string.Join(", ", missing)}. Run `npm run shortcut-icons` in src/Lanyard.Mobile.");
    }
}
