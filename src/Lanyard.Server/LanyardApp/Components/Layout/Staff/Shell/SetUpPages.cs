using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Components.Routing;

namespace Lanyard.App.Components.Layout.Staff.Shell;

// The pages an area is set up with once, kept behind one "Settings" link in its menu group. The sidebar
// builds that link from here and the page it opens (SetUpList) lists the same pages, so the two can't
// differ. A page whose module the location doesn't have is left out, as it is from the menu.
//
// Never put a page with a count here: the menu couldn't show it.
public static class SetUpPages
{
    // For managers, at a location with staff scheduling.
    public static NavItem Rota(IReadOnlySet<CompanyFeature> hidden)
    {
        List<NavItem> pages =
        [
            new("Staff", "/manage/rota/staff", "calendar") { ListIcon = "users" },
            new("Positions", "/manage/rota/positions", "calendar") { ListIcon = "id-card" },
            new("Shift templates", "/manage/rota/templates", "calendar") { ListIcon = "layers" }
        ];

        if (!hidden.Contains(CompanyFeature.Checklists))
        {
            pages.Add(new("Checklists", "/manage/checklists", "calendar", NavLinkMatch.All) { ListIcon = "list-checks" });
        }

        pages.AddRange(
        [
            new("Holidays", "/manage/rota/holidays", "calendar", Keywords: "bank holidays closed") { ListIcon = "calendar-days" },
            new("Time off types", "/manage/rota/time-off/types", "calendar") { ListIcon = "calendar-off" },
            new("Clock-in terminals", "/manage/rota/terminals", "calendar") { ListIcon = "scan-face" },
            new("General", "/manage/rota/settings", "calendar", Keywords: "rota settings") { FullName = "General rota settings", ListIcon = "settings" }
        ]);

        return new("Settings", "/manage/rota/set-up", "calendar", NavLinkMatch.All, Keywords: "setup set-up") { FullName = "Rota settings", Contents = pages };
    }

    // For managers, at a location with parties. Only Admins set up the import, so a Manager's link opens the
    // one page they'd have, instead of a list of it.
    public static NavItem Bookings(bool isAdmin)
    {
        NavItem parties = new("Party settings", "/manage/parties/settings", "party-popper", Keywords: "rooms menus setup set-up") { ListIcon = "party-popper" };

        return isAdmin
            ? new("Settings", "/manage/bookings/set-up", "calendar-days", NavLinkMatch.All, Keywords: "setup set-up")
            {
                FullName = "Bookings settings",
                Contents = [new("Booking import", "/manage/booking-import", "calendar-days", Keywords: "just step") { ListIcon = "refresh-cw" }, parties]
            }
            : parties with { Label = "Settings", FullName = "Party settings" };
    }

    // For managers.
    public static NavItem People(IReadOnlySet<CompanyFeature> hidden)
    {
        List<NavItem> pages =
        [
            new("Roles", "/manage/roles", "users", Keywords: "permissions") { ListIcon = "key-round" },
            new("Staff set-up", "/manage/staff-setup", "users") { ListIcon = "user-plus" }
        ];

        if (!hidden.Contains(CompanyFeature.Onboarding))
        {
            pages.Add(new("Onboarding", "/manage/onboarding", "users") { ListIcon = "clipboard-list" });
            pages.Add(new("Staff document types", "/manage/staff-documents/types", "users") { ListIcon = "file-text" });
        }

        return new("Settings", "/manage/people/set-up", "users", NavLinkMatch.All, Keywords: "setup set-up") { FullName = "People settings", Contents = pages };
    }
}
