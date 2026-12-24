using System.Text.RegularExpressions;

namespace Lanyard.App.Services.Undo;

/// <summary>
/// The Undo bar shows two lines at most. A long name is cut inside its quotes, so what is left
/// still reads as a sentence: Deleted “Staff meeting on Monday about the new rota…”
/// </summary>
public static partial class UndoMessage
{
    private const int LongestName = 40;

    public static string Shorten(string message) =>
        QuotedName().Replace(message, match =>
        {
            string name = match.Groups[1].Value;

            if (name.Length <= LongestName)
            {
                return match.Value;
            }

            int end = LongestName;

            // Never between the two halves of an emoji.
            if (char.IsHighSurrogate(name[end - 1]))
            {
                end--;
            }

            return $"“{name[..end].TrimEnd()}…”";
        });

    [GeneratedRegex("“([^”]*)”")]
    private static partial Regex QuotedName();
}
