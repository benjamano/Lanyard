using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.LaserGuns;

/// <summary>
/// The names of the guns behind some kiosks' scores. A kiosk's guns are the ones at its own
/// location, so gun 4 at one venue never gets gun 4's name from another.
/// </summary>
public sealed class GunNameLookup
{
    public static readonly GunNameLookup Empty = new([]);

    private readonly Dictionary<(Guid ClientId, int GunNumber), string> _names;

    private GunNameLookup(Dictionary<(Guid, int), string> names) => _names = names;

    /// <summary>Null when the gun has no name.</summary>
    public string? NameOf(Guid clientId, int gunNumber) => _names.GetValueOrDefault((clientId, gunNumber));

    /// <summary>
    /// Safe on an unfiltered (system) context: names only match kiosks of their own company.
    /// </summary>
    public static async Task<GunNameLookup> LoadAsync(ApplicationDbContext ctx, IEnumerable<Guid> clientIds, CancellationToken cancellationToken = default)
    {
        List<Guid> ids = [.. clientIds.Distinct()];

        if (ids.Count == 0)
        {
            return Empty;
        }

        var kiosks = await ctx.Clients
            .AsNoTracking()
            .TagWith("Company and location of the kiosks whose guns are being named")
            .TagWithCallSite()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.CompanyId, x.LocationId })
            .ToListAsync(cancellationToken);

        Dictionary<int, int> onlyLocations = await OnlyLocationsAsync(ctx,
            [.. kiosks.Where(x => x.LocationId is null).Select(x => x.CompanyId).Distinct()], cancellationToken);

        List<(Guid Id, int CompanyId, int LocationId)> placed = [];

        foreach (var kiosk in kiosks)
        {
            if (kiosk.LocationId is int own)
            {
                placed.Add((kiosk.Id, kiosk.CompanyId, own));
            }
            else if (onlyLocations.TryGetValue(kiosk.CompanyId, out int only))
            {
                placed.Add((kiosk.Id, kiosk.CompanyId, only));
            }
        }

        if (placed.Count == 0)
        {
            return Empty;
        }

        List<int> locationIds = [.. placed.Select(x => x.LocationId).Distinct()];

        var guns = await ctx.LaserGuns
            .AsNoTracking()
            .TagWith("Gun names at the locations of the kiosks being shown")
            .TagWithCallSite()
            .Where(x => x.IsActive && locationIds.Contains(x.LocationId))
            .Select(x => new { x.CompanyId, x.LocationId, x.GunNumber, x.Name })
            .ToListAsync(cancellationToken);

        Dictionary<(Guid, int), string> names = [];

        foreach ((Guid id, int companyId, int locationId) in placed)
        {
            foreach (var gun in guns.Where(x => x.LocationId == locationId && x.CompanyId == companyId))
            {
                names[(id, gun.GunNumber)] = gun.Name;
            }
        }

        return new GunNameLookup(names);
    }

    /// <summary>
    /// Companies with one open location, and which it is. A kiosk with no location set is there, so
    /// a single-venue company works without setting one (as GameBindingScope does for scores).
    /// </summary>
    public static async Task<Dictionary<int, int>> OnlyLocationsAsync(ApplicationDbContext ctx, List<int> companyIds, CancellationToken cancellationToken = default)
    {
        if (companyIds.Count == 0)
        {
            return [];
        }

        var locations = await ctx.Locations
            .AsNoTracking()
            .TagWith("Open locations of companies with a kiosk that has no location set")
            .TagWithCallSite()
            .Where(x => companyIds.Contains(x.CompanyId) && x.IsActive)
            .Select(x => new { x.Id, x.CompanyId })
            .ToListAsync(cancellationToken);

        return locations.GroupBy(x => x.CompanyId).Where(x => x.Count() == 1).ToDictionary(x => x.Key, x => x.Single().Id);
    }

    /// <summary>Names the guns in scores read without tracking, where they don't have one.</summary>
    public void Fill(Guid clientId, IEnumerable<GameResultPlayerScore> scores)
    {
        foreach (GameResultPlayerScore score in scores)
        {
            score.PlayerName = GunLabel.NameOrNull(score.PlayerName) ?? NameOf(clientId, score.GunId);
        }
    }
}
