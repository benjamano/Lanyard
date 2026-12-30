using System.Text.RegularExpressions;

namespace Lanyard.App.Components.Manager;

/// <summary>
/// Role names as people read them. Roles are stored under one-word names that the code checks
/// against ("CanManageDmxSystems"); this turns those into words ("Can manage DMX systems").
/// Names somebody typed are left as they are.
/// </summary>
public static partial class RoleDisplayNames
{
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordStart();

    public static string For(string? roleName)
    {
        if (string.IsNullOrEmpty(roleName))
        {
            return string.Empty;
        }

        bool isStoredAsOneWord = roleName == "PlatformAdmin"
            || (roleName.Length > 3 && roleName.StartsWith("Can", StringComparison.Ordinal) && char.IsUpper(roleName[3]));

        if (!isStoredAsOneWord)
        {
            return roleName;
        }

        string[] words = WordStart().Split(roleName);

        return string.Join(' ', words.Select((word, index) =>
            word == "Dmx" ? "DMX" : word == "Ai" ? "AI" : index == 0 ? word : word.ToLowerInvariant()));
    }
}
