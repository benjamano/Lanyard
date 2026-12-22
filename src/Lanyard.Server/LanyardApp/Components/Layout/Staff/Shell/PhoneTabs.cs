using Microsoft.AspNetCore.Components.Routing;

namespace Lanyard.App.Components.Layout.Staff.Shell;

// Which pages the phone's bottom bar holds. Four at most, beside Menu, which is always there.
// Out of the box they are Home, Shifts, Training and Chat; someone who lives on other pages can
// choose their own (Menu > Change tabs). The choice is kept in a cookie, so it belongs to the
// phone and the bar is right the moment the page is drawn, before anything has loaded.
public static class PhoneTabs
{
    public const string CookieName = "lanyard.tabs";
    public const int Max = 4;

    // A name longer than this takes a second line under its icon on a narrow phone.
    public const int OneLine = 11;

    private const char Separator = '|';
    private const string HomeHref = "/";

    public static readonly NavItem Home = new("Home", HomeHref, "house", NavLinkMatch.All);

    // What the cookie holds, or null when it holds nothing usable (which means "the usual four").
    public static IReadOnlyList<string>? Parse(string? cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie))
        {
            return null;
        }

        List<string> hrefs = cookie.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsPagePath)
            .Select(ShellNavState.Normalise)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Max)
            .ToList();

        return hrefs.Count > 0 ? hrefs : null;
    }

    public static string Format(IEnumerable<string> hrefs) =>
        string.Join(Separator, hrefs.Where(IsPagePath).Select(ShellNavState.Normalise).Distinct(StringComparer.OrdinalIgnoreCase).Take(Max));

    // The tabs to draw. A chosen page that isn't in this person's menu any more (their role
    // changed, or the location stopped using it) is left out; if that leaves nothing, they get
    // the usual four back.
    public static IReadOnlyList<NavItem> Resolve(IReadOnlyList<string>? chosen, IReadOnlyList<NavItem> links)
    {
        if (chosen is { Count: > 0 })
        {
            List<NavItem> tabs = [];

            foreach (string href in chosen.Take(Max))
            {
                if (href == HomeHref)
                {
                    tabs.Add(Home);
                }
                else if (Find(links, href) is NavItem link)
                {
                    tabs.Add(link with { Label = ShortLabel(link.Label) });
                }
            }

            if (tabs.Count > 0)
            {
                return tabs;
            }
        }

        return Usual(links);
    }

    // Every page that can be a tab, in menu order, Home first.
    public static IReadOnlyList<NavItem> Choices(IReadOnlyList<NavItem> links) =>
        [Home, .. links.Where(x => ShellNavState.Normalise(x.Href) != HomeHref)];

    // The one tab the current page belongs to, if any: an exact match, or the longest tab address
    // the page sits under (/rota/time-off is the My shifts page on another of its own tabs).
    public static NavItem? Current(IReadOnlyList<NavItem> tabs, string path)
    {
        path = ShellNavState.Normalise(path);

        return tabs
            .Where(tab => string.Equals(path, tab.Href, StringComparison.OrdinalIgnoreCase)
                || (tab.Href != HomeHref && path.StartsWith(tab.Href + "/", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(tab => tab.Href.Length)
            .FirstOrDefault();
    }

    // There is room for about nine letters under an icon.
    public static string ShortLabel(string label) =>
        label.StartsWith("My ", StringComparison.Ordinal) && label.Length > 3
            ? char.ToUpperInvariant(label[3]) + label[4..]
            : label;

    private static IReadOnlyList<NavItem> Usual(IReadOnlyList<NavItem> links)
    {
        List<NavItem> tabs = [Home];

        if (Find(links, "/rota") is not null)
        {
            tabs.Add(new NavItem("Shifts", "/rota", "calendar"));
        }

        if (Find(links, "/training") is not null)
        {
            tabs.Add(new NavItem("Training", "/training", "graduation-cap"));
        }

        if (Find(links, "/chat") is NavItem chat)
        {
            tabs.Add(chat);
        }

        return tabs;
    }

    private static NavItem? Find(IReadOnlyList<NavItem> links, string href) =>
        links.FirstOrDefault(x => string.Equals(ShellNavState.Normalise(x.Href), href, StringComparison.OrdinalIgnoreCase));

    // An address inside Lanyard, and nothing that could be anything else.
    private static bool IsPagePath(string href) =>
        href.Length is > 0 and <= 120
        && href[0] == '/'
        && !href.StartsWith("//", StringComparison.Ordinal)
        && href.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_');
}
