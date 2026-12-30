using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Lanyard.App.Components.UI;

/// <summary>
/// The open section or tab of a page, kept in the address: each one chosen is a step the browser's Back goes
/// through, and a link to the page opens the same one. LySections does it by itself when it's given a Query;
/// a page with any other tabs uses SectionMoves.
/// </summary>
public static class SectionAddress
{
    // The names a section goes by in an address.
    private static readonly string[] Names = ["section", "tab", "topic"];

    // My shifts is one page whose tabs each have an address of their own.
    private const string MyShifts = "/rota";
    private static readonly string[] MyShiftsTabs = ["/rota/open", "/rota/hours", "/rota/time-off", "/rota/availability"];

    public static string? SectionIn(string address, string name) =>
        QueryHelpers.ParseQuery(new Uri(address).Query).TryGetValue(name, out Microsoft.Extensions.Primitives.StringValues values)
            && values.ToString() is { Length: > 0 } key ? key : null;

    /// <summary>The page an address is on, whichever of its tabs is open.</summary>
    public static string PageOf(Uri address) => PageOf(address.AbsolutePath);

    /// <summary>As PageOf(Uri), for the path alone.</summary>
    public static string PageOf(string path)
    {
        path = path.TrimEnd('/').ToLowerInvariant();

        return MyShiftsTabs.Contains(path) ? MyShifts : path;
    }

    /// <summary>
    /// Going from one section to another of the same page, which loses nothing. Another location, or the same
    /// address again (a refresh), does.
    /// </summary>
    public static bool IsOnlyAnotherSection(Uri from, Uri to) =>
        from != to && PageOf(from) == PageOf(to) && Rest(from).SequenceEqual(Rest(to));

    // Everything in the address that isn't the section.
    private static IEnumerable<string> Rest(Uri address) => QueryHelpers.ParseQuery(address.Query)
        .Where(x => !Names.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
        .Select(x => $"{x.Key.ToLowerInvariant()}={x.Value}")
        .Order(StringComparer.Ordinal);
}

/// <summary>
/// Puts the tab somebody chooses in the address, for one page. The address only changes once their browser says so,
/// so on a slow connection an earlier choice can arrive after a later one was made: IsOlder says to pass it over.
/// </summary>
public sealed class SectionMoves(NavigationManager navigation)
{
    // Asked for and not there yet, oldest first.
    private readonly List<string> _asked = [];

    /// <summary>Opens the section in the address. Null takes it out, for the page's usual one.</summary>
    public void GoTo(string name, string? key) => GoTo(navigation.GetUriWithQueryParameter(name, key));

    /// <summary>For a page whose tabs have an address each. Does nothing when it's the one they are on.</summary>
    public void GoTo(string address)
    {
        string target = navigation.ToAbsoluteUri(address).AbsoluteUri;

        if (target == (_asked.LastOrDefault() ?? navigation.Uri))
        {
            return;
        }

        _asked.Add(target);
        navigation.NavigateTo(target);
    }

    /// <summary>Whether the address is one asked for before the latest, which is still on its way.</summary>
    public bool IsOlder(string address)
    {
        if (_asked.Count > 0 && _asked[^1] != address && _asked.Contains(address))
        {
            return true;
        }

        _asked.Clear();

        return false;
    }
}
