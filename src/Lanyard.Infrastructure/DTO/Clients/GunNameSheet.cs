namespace Lanyard.Infrastructure.DTO.Clients;

/// <param name="Name">Blank while the gun goes by its number.</param>
public sealed record GunNameRow(int Number, string Name);

/// <summary>
/// The gun names on a kiosk's settings page. They belong to the kiosk's location, so every kiosk
/// there shows the same ones. Two are equal when they hold the same names for the same location,
/// whatever unnamed guns are listed.
/// </summary>
public sealed record GunNameSheet
{
    public static readonly GunNameSheet None = new();

    /// <summary>Null when the kiosk has no location, so there is nowhere to keep names.</summary>
    public int? LocationId { get; init; }
    public string LocationName { get; init; } = string.Empty;

    /// <summary>In number order, unnamed ones included.</summary>
    public IReadOnlyList<GunNameRow> Guns { get; init; } = [];

    private IEnumerable<GunNameRow> Named => Guns.Where(x => x.Name.Length > 0);

    public string NameOf(int number) => Guns.FirstOrDefault(x => x.Number == number)?.Name ?? string.Empty;

    public GunNameSheet With(int number, string name) =>
        this with { Guns = [.. Guns.Where(x => x.Number != number).Append(new GunNameRow(number, name.Trim())).OrderBy(x => x.Number)] };

    /// <summary>What was read again, keeping the names changed here since <paramref name="saved"/>.</summary>
    public GunNameSheet Over(GunNameSheet saved, GunNameSheet read)
    {
        // The kiosk has moved, so what was typed here is about another location's guns.
        if (read.LocationId != LocationId)
        {
            return read;
        }

        GunNameSheet result = read;

        foreach (GunNameRow gun in Guns)
        {
            if (gun.Name != saved.NameOf(gun.Number))
            {
                result = result.With(gun.Number, gun.Name);
            }
            else if (!read.Guns.Any(x => x.Number == gun.Number))
            {
                // Added here and still blank, or cleared by someone else since: keep its box.
                result = result.With(gun.Number, string.Empty);
            }
        }

        return result;
    }

    public bool Equals(GunNameSheet? other) => other is not null && LocationId == other.LocationId && Named.SequenceEqual(other.Named);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(LocationId);

        foreach (GunNameRow gun in Named)
        {
            hash.Add(gun);
        }

        return hash.ToHashCode();
    }
}
