using System.Text;
using System.Text.RegularExpressions;
using Lanyard.Application.Services.Projection.Bindings;

namespace Lanyard.Application.Services.Speech;

/// <summary>
/// Announcement words with live parts in braces: "{party.child-name}'s party, please come to the
/// arena." The parts are the same live data sources projection screens use.
/// </summary>
public static partial class SpeechTemplate
{
    [GeneratedRegex(@"\{([a-z0-9.\-]+)\}")]
    private static partial Regex TokenPattern();

    /// <summary>The live parts that can go in an announcement, in the order the editor offers them.</summary>
    public static IReadOnlyList<ProjectionBindingDescriptor> Parts { get; } =
    [
        .. new[]
        {
            ProjectionBindingKeys.PartyChildName,
            ProjectionBindingKeys.PartyWelcome,
            ProjectionBindingKeys.PartyNextUp,
            ProjectionBindingKeys.GameTimeLeft,
            ProjectionBindingKeys.GameLeadingTeam,
            ProjectionBindingKeys.LastGameWinner,
            ProjectionBindingKeys.TopScoreToday,
            ProjectionBindingKeys.OpeningHoursToday
        }
        .Select(ProjectionBindingCatalogue.Find)
        .OfType<ProjectionBindingDescriptor>()
    ];

    public static string Token(string key) => "{" + key + "}";

    /// <summary>What a part might say, so a preview sounds like the real thing.</summary>
    public static string ExampleFor(string key) => key switch
    {
        ProjectionBindingKeys.PartyChildName => "Ava",
        ProjectionBindingKeys.PartyWelcome => "Happy 7th birthday, Ava!",
        ProjectionBindingKeys.PartyNextUp => "Laser tag at 14:30",
        ProjectionBindingKeys.GameTimeLeft => "2 minutes",
        ProjectionBindingKeys.GameLeadingTeam => "Red team",
        ProjectionBindingKeys.LastGameWinner => "Gun 4 with 12,500",
        ProjectionBindingKeys.TopScoreToday => "Gun 7 with 15,200",
        ProjectionBindingKeys.OpeningHoursToday => "10:00 to 18:00",
        _ => ProjectionBindingCatalogue.Find(key)?.DefaultFallback ?? string.Empty
    };

    public static IReadOnlyList<string> Keys(string? text) =>
        string.IsNullOrEmpty(text) ? [] : TokenPattern().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToList();

    public static bool HasParts(string? text) => Keys(text).Count > 0;

    /// <summary>Null when fine, otherwise why not: an unknown part, or a fallback that has parts of its own.</summary>
    public static string? Validate(string? text, string? fallback)
    {
        List<string> unknown = Keys(text).Where(k => Parts.All(p => p.Key != k)).ToList();

        if (unknown.Count > 0)
        {
            return $"{Token(unknown[0])} isn't something an announcement can say. Use Insert to add a live part.";
        }

        if (!HasParts(text))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(fallback))
        {
            return "Type what to say instead when a live part has nothing to say, such as when there's no party on.";
        }

        if (HasParts(fallback))
        {
            return "The words to say instead can't have live parts of their own.";
        }

        return null;
    }

    /// <summary>
    /// The words with every part filled in, or null if any part has nothing to say right now, so
    /// the whole fallback sentence is spoken instead of a sentence with a gap in it.
    /// </summary>
    public static async Task<string?> FillAsync(string text, Func<string, Task<string?>> resolve)
    {
        Dictionary<string, string> values = [];

        foreach (string key in Keys(text))
        {
            if (await resolve(key) is not { Length: > 0 } value)
            {
                return null;
            }

            values[key] = value;
        }

        StringBuilder filled = new(text.Length + 32);
        int at = 0;

        foreach (Match match in TokenPattern().Matches(text))
        {
            filled.Append(text, at, match.Index - at);
            filled.Append(values[match.Groups[1].Value]);
            at = match.Index + match.Length;
        }

        filled.Append(text, at, text.Length - at);

        return filled.ToString();
    }
}
