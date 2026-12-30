using System.Text;
using System.Text.RegularExpressions;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// Which party a venue screen shows, and the words it shows for it. Pure, so the choice and the
/// wording can be tested at fixed instants without a kiosk, a program or a database.
/// </summary>
public static partial class PartyScreen
{
    /// <summary>A party shows from this long before its start, so the welcome is up as families arrive.</summary>
    public static readonly TimeSpan ShowBeforeStart = TimeSpan.FromMinutes(15);

    public const int MaxNameLength = 40;

    /// <summary>
    /// The party for a screen: among parties showing now (from 15 minutes before their start until
    /// their end), those in the kiosk's room if it has one and any match, otherwise every one at the
    /// location. Of those, the one that started most recently; if none has started, the next to
    /// start. A tie goes to the party booked first.
    /// </summary>
    public static PartySlot? Choose(IEnumerable<PartySlot> parties, string? kioskRoom, DateTime nowUtc)
    {
        List<PartySlot> showing = [.. parties.Where(p => p.StartUtc - ShowBeforeStart <= nowUtc && nowUtc < p.EndUtc)];

        if (showing.Count == 0)
        {
            return null;
        }

        if (PartyRooms.Normalise(kioskRoom) is not null)
        {
            List<PartySlot> inRoom = [.. showing.Where(p => PartyRooms.Matches(kioskRoom, p.Room))];

            if (inRoom.Count > 0)
            {
                showing = inRoom;
            }
        }

        List<PartySlot> started = [.. showing.Where(p => p.StartUtc <= nowUtc)];

        return started.Count > 0
            ? started.OrderByDescending(p => p.StartUtc).ThenBy(p => p.CreateDate).First()
            : showing.OrderBy(p => p.StartUtc).ThenBy(p => p.CreateDate).First();
    }

    /// <summary>
    /// The child's first name only: "Ava Smith" gives "Ava", "Ava and Leo Smith" gives "Ava &amp; Leo"
    /// (twins share a party). Null when there's nothing to show, or when it isn't clear which word is
    /// the first name ("Smith, Ava", "Miss Smith", "Smith family", "Smith J"), because it could be the
    /// surname.
    /// </summary>
    public static string? FirstName(string? childName)
    {
        if (string.IsNullOrWhiteSpace(childName))
        {
            return null;
        }

        StringBuilder clean = new(childName.Length);

        foreach (char c in childName)
        {
            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        List<string[]> people = [.. AndSplitter().Split(clean.ToString())
            .Select(part => part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(words => words.Length > 0)];

        List<string?> firstNames = [.. people.Select(FirstNameOf)];

        if (firstNames.Count == 0 || firstNames.Contains(null))
        {
            return null;
        }

        string joined = string.Join(" & ", firstNames);

        return joined.Length > MaxNameLength ? joined[..MaxNameLength].TrimEnd() : joined;
    }

    // One person's first name, or null for anything that might not be one.
    private static string? FirstNameOf(string[] words)
    {
        // "Ava, Leo's friend" or "Smith, 7": what comes before a comma could be either name.
        if (words[0].EndsWith(','))
        {
            return null;
        }

        string line = Age().Replace(string.Join(' ', words), string.Empty);
        words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // The surname is often written first with one of these after it: "Smith Jones, Ava", "Smith - Ava".
        if (words.Length == 0 || line.IndexOfAny(Separators) >= 0 || words.Any(x => EndsWithDash(x) || NotNames.Contains(Bare(x))))
        {
            return null;
        }

        // A full stop after a name on its own is only a full stop.
        string first = words.Length == 1 ? words[0].TrimEnd('.') : words[0];

        // "Smith J" can't be told from "Ava S".
        if (!PlainName().IsMatch(first) || (words.Length > 1 && Bare(words[^1]).Length == 1))
        {
            return null;
        }

        // "SMITH Ava" is how some people write the surname first, and "AJ Smith" is initials.
        return IsCapitals(first) && words.Skip(1).Any(IsInSmallLetters) ? null : first;
    }

    private static readonly char[] Separators = [',', ';', ':', '/', '\\', '|', '(', ')', '[', ']', '\u2013', '\u2014'];

    private static bool EndsWithDash(string word) => word[0] == '-' || word[^1] == '-';

    private static string Bare(string word) => word.Trim([.. word.Where(x => !char.IsLetterOrDigit(x))]);

    private static bool IsCapitals(string word) => !word.Any(char.IsLower) && word.Any(char.IsUpper);

    // Goes by the last letter, because "McDONALD" is in capitals too.
    private static bool IsInSmallLetters(string word) => char.IsLower(word.LastOrDefault(char.IsLetter)) && !SurnameParts.Contains(word);

    // An age on the end: "7", "(7)", ", age 7", "turning 7", "7th", "- 7 years old".
    [GeneratedRegex(@"[\s,(\-\u2013]*(?<![\p{L}\d])(?:(?:turning|aged?)\s*)?\d{1,2}(?:st|nd|rd|th)?(?:\s*(?:yrs?|years?|yo)(?:\s+old)?)?[\s).]*$", RegexOptions.IgnoreCase)]
    private static partial Regex Age();

    // Two letters or more, with hyphens and apostrophes only inside it. "Smith's" isn't one.
    [GeneratedRegex(@"^(?=.{2})(?!.*['\u2019]s$)\p{L}[\p{L}\p{M}]*(?:['\u2018\u2019\u02BC`\u00B4\-\u2010\u2011]\p{L}[\p{L}\p{M}]*)*$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainName();

    // Titles and words for a group, wherever they come: what's beside them is often a surname.
    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mr", "Mrs", "Ms", "Miss", "Mx", "Master", "Dr", "Prof", "Rev", "Sir", "Lady", "The",
        "family", "families", "household", "party", "birthday", "bday", "b'day", "b\u2019day", "group", "children", "kids",
        "boys", "girls", "brothers", "sisters", "siblings", "twins", "triplets", "cousins", "friends"
    };

    // Small letters even when the rest of the name is in capitals: "AVA van DYK".
    private static readonly HashSet<string> SurnameParts = new(StringComparer.Ordinal)
    {
        "van", "von", "der", "den", "de", "del", "da", "di", "la", "le", "al", "el", "bin", "of"
    };

    /// <summary>"Happy 7th birthday, Ava!", or "Happy birthday, Ava!" without an age.</summary>
    public static string? Welcome(PartySlot party)
    {
        if (FirstName(party.ChildName) is not string name)
        {
            return null;
        }

        return party.ChildAgeTurning is int age and > 0 and < 120
            ? $"Happy {Ordinal(age)} birthday, {name}!"
            : $"Happy birthday, {name}!";
    }

    /// <summary>
    /// The party's next laser tag or food time still to come, as "Laser tag at 14:30" or "Food at
    /// 15:00" (venue time). Null once both have passed, or the party has neither.
    /// </summary>
    public static string? NextUp(PartySlot party, DateTime nowUtc)
    {
        (string Label, DateTime At)? next = new (string Label, DateTime? At)[]
            {
                ("Laser tag", party.LaserTagTimeUtc),
                ("Food", party.EatTimeUtc)
            }
            .Where(x => x.At is DateTime at && at > nowUtc)
            .Select(x => ((string Label, DateTime At)?)(x.Label, x.At!.Value))
            .OrderBy(x => x!.Value.At)
            .FirstOrDefault();

        return next is (string label, DateTime when) ? $"{label} at {RotaTime.LocalTime(when):HH\\:mm}" : null;
    }

    public static string Ordinal(int n)
    {
        string suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch
        {
            1 => "st",
            2 => "nd",
            3 => "rd",
            _ => "th"
        };

        return $"{n}{suffix}";
    }

    [GeneratedRegex(@"\s*(?:&|\+|\band\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex AndSplitter();
}
