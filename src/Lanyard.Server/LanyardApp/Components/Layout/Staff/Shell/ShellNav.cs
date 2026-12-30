using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Components.Routing;

namespace Lanyard.App.Components.Layout.Staff.Shell;

// One destination in the staff navigation. Shared by the sidebar, the command palette, the top
// bar's breadcrumb and the phone tab bar, so all four always agree on what exists and where it is.
public sealed record NavItem(
    string Label,
    string Href,
    string Icon,
    NavLinkMatch Match = NavLinkMatch.Prefix,
    int Count = 0,
    string? CountLabel = null,
    IReadOnlyList<NavItem>? Children = null,
    string? Keywords = null)
{
    public bool IsGroup => Children is { Count: > 0 };

    // Pages opened from this one rather than from the menu: the ones behind a Settings link, or a button
    // on the page. Still found by search, the phone's tabs and the breadcrumb, which all read AllLinks.
    public IReadOnlyList<NavItem>? Contents { get; init; }

    // For places without the group's heading above them: "Rota settings", where the menu says "Settings".
    public string? FullName { get; init; }

    public string NameOnItsOwn => FullName ?? Label;

    // The icon in a Settings page's list. Icon is the one the phone's tabs and shortcuts use.
    public string? ListIcon { get; init; }

    // A group's own Href is only a key; its children are the real links.
    public int TotalCount => IsGroup ? Children!.Sum(x => x.Count) : Count;
}

public sealed record NavSection(string? Title, IReadOnlyList<NavItem> Items);

// Where the current URL sits in the navigation. SetUp is the link whose Contents the page is in, if any.
public sealed record NavLocation(NavSection Section, NavItem? Group, NavItem Item, NavItem? SetUp = null);

// Per-circuit holder for what the shell shows. The sidebar works out the navigation (it owns the
// role checks and live counts), MainLayout fills in the branding, and the other shell parts read
// both from here.
public sealed class ShellNavState
{
    public IReadOnlyList<NavSection> Sections { get; private set; } = [];

    public string? UserName { get; private set; }
    public string? RoleLabel { get; private set; }

    public string? CompanyName { get; private set; }
    public string? LocationName { get; private set; }
    public string? LogoUrl { get; private set; }

    // The seasonal decorations this person sees at the moment, if any.
    public SeasonalTheme Season { get; private set; } = SeasonalTheme.None;

    public event Action? Changed;

    // Booked sessions may have been switched on or off, and the menu only has Sessions while they're on.
    public event Action? SessionsSwitched;

    public void RaiseSessionsSwitched() => SessionsSwitched?.Invoke();

    public void SetNavigation(IReadOnlyList<NavSection> sections, string? userName, string? roleLabel)
    {
        Sections = sections;
        UserName = userName;
        RoleLabel = roleLabel;
        Changed?.Invoke();
    }

    public void SetBranding(string? companyName, string? locationDisplayName, string? logoUrl)
    {
        CompanyName = companyName;
        LogoUrl = logoUrl;

        // Location display names are "Company Location"; the company is already shown above it.
        LocationName = companyName is not null && locationDisplayName is not null
            && locationDisplayName.StartsWith(companyName + " ", StringComparison.OrdinalIgnoreCase)
                ? locationDisplayName[(companyName.Length + 1)..]
                : locationDisplayName;

        Changed?.Invoke();
    }

    public void SetSeason(SeasonalTheme season)
    {
        if (Season == season)
        {
            return;
        }

        Season = season;
        Changed?.Invoke();
    }

    // Every page this person can open from here, the ones not in the menu itself included.
    public IEnumerable<(NavSection Section, NavItem? Group, NavItem Item)> AllLinks()
    {
        foreach (NavSection section in Sections)
        {
            foreach (NavItem item in section.Items)
            {
                if (item.IsGroup)
                {
                    foreach (NavItem child in item.Children!)
                    {
                        yield return (section, item, child);

                        foreach (NavItem page in child.Contents ?? [])
                        {
                            yield return (section, item, page);
                        }
                    }
                }
                else
                {
                    yield return (section, null, item);
                }
            }
        }
    }

    // The single best match for a path: an exact match first, otherwise the longest prefix match.
    // Exactly one link is ever "current", even where hrefs nest (/manage/rota and /manage/rota/staff).
    public NavLocation? Locate(string path)
    {
        path = Normalise(path);

        NavLocation? best = null;
        int bestLength = -1;

        foreach ((NavSection section, NavItem? group, NavItem item) in AllLinks())
        {
            string href = Normalise(item.Href);
            bool exact = string.Equals(path, href, StringComparison.OrdinalIgnoreCase);
            bool prefix = item.Match == NavLinkMatch.Prefix && href != "/"
                && path.StartsWith(href + "/", StringComparison.OrdinalIgnoreCase);

            if (!exact && !prefix)
            {
                continue;
            }

            int length = exact ? int.MaxValue : href.Length;

            if (length > bestLength)
            {
                best = new NavLocation(section, group, item);
                bestLength = length;
            }
        }

        // A detail page under an exact-match link (/manage/rota/123 under Rota Builder) still
        // belongs to that area for the breadcrumb.
        if (best is null)
        {
            foreach ((NavSection section, NavItem? group, NavItem item) in AllLinks())
            {
                string href = Normalise(item.Href);

                if (href != "/" && path.StartsWith(href + "/", StringComparison.OrdinalIgnoreCase) && href.Length > bestLength)
                {
                    best = new NavLocation(section, group, item);
                    bestLength = href.Length;
                }
            }
        }

        return best is null ? null : best with { SetUp = SetUpFor(best.Item) };
    }

    // The link a page is behind, or null for a page with its own place in the menu.
    public NavItem? SetUpFor(NavItem item) =>
        AllLinks().Select(x => x.Item).FirstOrDefault(x => x.Contents?.Any(page => page.Href == item.Href) == true);

    public static string Normalise(string path)
    {
        int cut = path.IndexOfAny(['?', '#']);
        string trimmed = (cut >= 0 ? path[..cut] : path).TrimEnd('/');
        return trimmed.Length == 0 ? "/" : (trimmed.StartsWith('/') ? trimmed : "/" + trimmed);
    }
}
