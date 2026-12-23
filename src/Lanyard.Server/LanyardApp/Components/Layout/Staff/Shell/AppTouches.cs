namespace Lanyard.App.Components.Layout.Staff.Shell;

// One entry in the list a phone shows when the app's icon is held down. Id is the page's address;
// the icons are names the phone already has (an SF Symbol on iPhone, a drawable built into the
// Android app), so nothing is downloaded to draw them.
public sealed record AppShortcut(string Id, string Title, string? IosIcon, string? AndroidIcon);

// What the iPhone and Android apps show outside the page: the number on the app's icon and the
// shortcuts under it. Both come from the menu the person already has, so neither can offer a page
// or count something their role or location doesn't have. lanyardShell.js hands them to the phone.
public static class AppTouches
{
    private const string AndroidIconPrefix = "shortcut_";

    // Menu icon -> SF Symbol. Every icon the menu uses is here (AppTouchesTests checks), and
    // src/Lanyard.Mobile/scripts/shortcut-icons.mjs draws the Android icon for each name in this
    // list, so add a menu icon here and run that script.
    public static readonly IReadOnlyDictionary<string, string> IosIcons = new Dictionary<string, string>
    {
        ["bell"] = "bell",
        ["book-open"] = "book",
        ["building"] = "building.2",
        ["calendar"] = "calendar",
        ["calendar-clock"] = "calendar.badge.clock",
        ["calendar-days"] = "calendar",
        ["calendar-off"] = "calendar.badge.minus",
        ["chart-area"] = "chart.bar",
        ["circle-question-mark"] = "questionmark.circle",
        ["eighth-notes"] = "music.note",
        ["folder"] = "folder",
        ["graduation-cap"] = "graduationcap",
        ["house"] = "house",
        ["layout-dashboard"] = "square.grid.2x2",
        ["lightbulb"] = "lightbulb",
        ["list-checks"] = "checklist",
        ["megaphone"] = "megaphone",
        ["message-square-heart"] = "heart",
        ["messages-square"] = "bubble.left.and.bubble.right",
        ["monitor"] = "tv",
        ["party-popper"] = "party.popper",
        ["speaker"] = "speaker.wave.2",
        ["users"] = "person.2",
        ["workflow"] = "arrow.triangle.branch",
    };

    // The number on the app's icon: everything the menu is counting for this person (unread chat,
    // requests waiting, open alerts), each page once.
    public static int BadgeCount(IEnumerable<NavItem> links) =>
        links
            .DistinctBy(x => ShellNavState.Normalise(x.Href), StringComparer.OrdinalIgnoreCase)
            .Sum(x => Math.Max(0, x.Count));

    // The shortcuts under the app's icon: the phone's tabs, without Home, which is where the app
    // opens anyway.
    public static IReadOnlyList<AppShortcut> Shortcuts(IEnumerable<NavItem> tabs) =>
        [.. tabs
            .Where(x => ShellNavState.Normalise(x.Href) != PhoneTabs.Home.Href)
            .Select(x => new AppShortcut(
                ShellNavState.Normalise(x.Href),
                x.Label,
                IosIcons.GetValueOrDefault(x.Icon),
                IosIcons.ContainsKey(x.Icon) ? AndroidIcon(x.Icon) : null))];

    // The drawable the Android app keeps for a menu icon.
    public static string AndroidIcon(string icon) => AndroidIconPrefix + icon.Replace('-', '_');
}
