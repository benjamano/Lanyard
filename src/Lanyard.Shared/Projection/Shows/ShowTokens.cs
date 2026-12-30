using System.Text;
using System.Text.RegularExpressions;

namespace Lanyard.Shared.Projection.Shows;

public readonly record struct ShowToken(string Key, string? Fallback);

/// <summary>
/// Live data in scene text: <c>{party.child-name}</c>, or <c>{party.child-name|Birthday star}</c>
/// with the text to show when the source has nothing (and on an offline kiosk, which never has
/// live data). Only lowercase dotted keys count as tokens, so ordinary braces in text stay as typed.
/// Shared so the server, the editor preview and the offline player read tokens the same way.
/// </summary>
public static partial class ShowTokens
{
    [GeneratedRegex(@"\{(?<key>[a-z][a-z0-9-]*(?:\.[a-z0-9-]+)+)(?:\|(?<fallback>[^{}]*))?\}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    public static IReadOnlyList<ShowToken> Find(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return TokenPattern().Matches(text)
            .Select(m => new ShowToken(m.Groups["key"].Value, m.Groups["fallback"].Success ? m.Groups["fallback"].Value : null))
            .ToList();
    }

    /// <summary>
    /// Swaps each token for <paramref name="valueFor"/>'s answer, or its own fallback when that is
    /// null or blank, or else <paramref name="defaultFallbackFor"/>'s.
    /// </summary>
    public static string Render(string? text, Func<string, string?> valueFor, Func<string, string?>? defaultFallbackFor = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return TokenPattern().Replace(text, m =>
        {
            string key = m.Groups["key"].Value;
            string? value = valueFor(key);

            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }

            if (m.Groups["fallback"].Success && !string.IsNullOrWhiteSpace(m.Groups["fallback"].Value))
            {
                return m.Groups["fallback"].Value;
            }

            return defaultFallbackFor?.Invoke(key) ?? string.Empty;
        });
    }

    /// <summary>The text with every token replaced by its fallback: what an offline kiosk shows.</summary>
    public static string RenderFallbacks(string? text, Func<string, string?>? defaultFallbackFor = null) =>
        Render(text, _ => null, defaultFallbackFor);

    /// <summary>Builds a token. A fallback can't hold braces, so they're dropped.</summary>
    public static string Token(string key, string? fallback = null)
    {
        StringBuilder builder = new();
        builder.Append('{').Append(key);

        string cleaned = (fallback ?? string.Empty).Replace("{", string.Empty).Replace("}", string.Empty).Trim();

        if (cleaned.Length > 0)
        {
            builder.Append('|').Append(cleaned);
        }

        return builder.Append('}').ToString();
    }
}
