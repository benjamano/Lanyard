using System.Globalization;
using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Infrastructure.Models;

/// <summary>What a location's gun names have to follow. Shared by the page and the save.</summary>
public static class GunNameRules
{
    /// <summary>Longer than this doesn't fit a column on the scoreboard.</summary>
    public const int MaxLength = 12;

    public const int MaxNumber = 999;

    /// <summary>What's wrong with each gun's name, by its number. Blank names are fine.</summary>
    public static IReadOnlyDictionary<int, string> Problems(IEnumerable<GunNameRow> guns)
    {
        List<GunNameRow> named = [.. guns.Select(x => x with { Name = x.Name.Trim() }).Where(x => x.Name.Length > 0).OrderBy(x => x.Number)];
        Dictionary<int, string> problems = [];

        foreach (GunNameRow gun in named)
        {
            if (gun.Name.Length > MaxLength)
            {
                problems[gun.Number] = $"Enter {MaxLength} characters or fewer";
            }
            else if (SameAs(gun, named) is int other)
            {
                problems[gun.Number] = $"Same name as gun {other}";
            }
        }

        return problems;
    }

    // "Gun 7" is what gun 7 is called while it has no name, so no other gun can have it.
    private static int? SameAs(GunNameRow gun, List<GunNameRow> named)
    {
        if (named.FirstOrDefault(x => x.Number != gun.Number && string.Equals(x.Name, gun.Name, StringComparison.OrdinalIgnoreCase)) is GunNameRow same)
        {
            return same.Number;
        }

        return gun.Name.StartsWith("gun", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(gun.Name.AsSpan(3), NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out int number)
            && number != gun.Number
                ? number
                : null;
    }
}
