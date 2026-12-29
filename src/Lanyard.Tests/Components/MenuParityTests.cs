using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// The classic and new looks each have their own menu. A page added to one and not the other would be
// unreachable for half the staff, so both have to link to the same places. The new menu keeps the pages
// an area is set up with once behind a Settings link: those count, because the page it opens lists them.
[TestClass]
public partial class MenuParityTests
{
    [GeneratedRegex("Href=\"(/[^\"@]*)\"")]
    private static partial Regex ClassicLink();

    [GeneratedRegex("new\\(\"[^\"]+\", \"(/[^\"]*)\"|NavItem\\(\"[^\"]+\", \"(/[^\"]*)\"|\\? \"[^\"]+\" : \"[^\"]+\", \"(/[^\"]*)\"|href=\"(/[^\"@]*)\"")]
    private static partial Regex NewLink();

    private static HashSet<string> LinksIn(string file, Regex pattern, [CallerFilePath] string thisFile = "")
    {
        string layout = Path.Combine(Path.GetDirectoryName(thisFile)!, "../../Lanyard.Server/LanyardApp/Components/Layout/Staff");

        return pattern.Matches(File.ReadAllText(Path.Combine(layout, file)))
            .Select(m => m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value)
            .ToHashSet();
    }

    [TestMethod]
    public void BothMenus_LinkToTheSamePages()
    {
        HashSet<string> classic = LinksIn("NavMenu.razor", ClassicLink());
        HashSet<string> current = LinksIn("Shell/AppSidebar.razor", NewLink());
        HashSet<string> behindSetUp = LinksIn("Shell/SetUpPages.cs", NewLink());

        Assert.AreEqual(0, current.Intersect(behindSetUp).Count(), "A page is in the menu and behind Settings: " + string.Join(", ", current.Intersect(behindSetUp)));
        current.UnionWith(behindSetUp);

        // Signed-out links, and links the new menu has in its footer instead of the page's.
        classic.Remove("/login");
        current.ExceptWith(["/privacy", "/whats-new"]);

        // The Settings pages themselves: lists of pages the classic menu shows one by one.
        current.ExceptWith(["/manage/rota/set-up", "/manage/people/set-up", "/manage/bookings/set-up"]);

        // On What's on in the classic look, which this address goes to there.
        current.Remove("/manage/sessions");

        // Part of Parties in the new look, where its address goes to the same day in the diary.
        classic.Remove("/manage/whats-on");

        Assert.IsTrue(classic.Count > 40, "The classic menu's links weren't found; has NavMenu.razor changed shape?");
        CollectionAssert.AreEquivalent(classic.Order().ToList(), current.Order().ToList(),
            $"Only in the classic menu: {string.Join(", ", classic.Except(current))}. Only in the new one: {string.Join(", ", current.Except(classic))}.");
    }
}
