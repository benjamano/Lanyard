using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Lanyard.Application.Services.LaserGuns;

public interface IGunNameService
{
    /// <summary>The names at the kiosk's location, with the guns that have played there but have no name.</summary>
    Task<Result<GunNameSheet>> GetForKioskAsync(Guid clientId);

    /// <summary>Writes only the names that differ from <paramref name="saved"/>, so two people can name different guns.</summary>
    Task<Result<bool>> SaveAsync(Guid clientId, GunNameSheet saved, GunNameSheet wanted);

    /// <summary>The kiosk's location changed, so its live scores need the new location's names.</summary>
    void KioskMoved();
}

public class GunNameService(
    IDbContextFactory<ApplicationDbContext> factory,
    ILiveGunNames live,
    IHallOfFameCache hallOfFameCache,
    ILogger<GunNameService> logger) : IGunNameService
{
    // A gun that hasn't played for this long, and has no name, isn't listed.
    private const int SeenWithinDays = 90;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ILiveGunNames _live = live;
    private readonly IHallOfFameCache _hallOfFameCache = hallOfFameCache;
    private readonly ILogger<GunNameService> _logger = logger;

    public async Task<Result<GunNameSheet>> GetForKioskAsync(Guid clientId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var kiosk = await ctx.Clients
                .AsNoTracking()
                .TagWith("Company and location of the kiosk whose gun names are being edited")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => new { x.CompanyId, x.LocationId })
                .FirstOrDefaultAsync();

            if (kiosk is null)
            {
                return Result<GunNameSheet>.Fail("That kiosk doesn't exist.");
            }

            int? onlyLocationId = await OnlyLocationAsync(ctx, kiosk.CompanyId);

            if ((kiosk.LocationId ?? onlyLocationId) is not int locationId)
            {
                return Result<GunNameSheet>.Ok(GunNameSheet.None);
            }

            string? locationName = await ctx.Locations
                .AsNoTracking()
                .TagWith("Name of the location whose guns are being named")
                .TagWithCallSite()
                .Where(x => x.Id == locationId && x.CompanyId == kiosk.CompanyId)
                .Select(x => x.Name)
                .FirstOrDefaultAsync();

            if (locationName is null)
            {
                return Result<GunNameSheet>.Ok(GunNameSheet.None);
            }

            List<GunNameRow> guns = await ctx.LaserGuns
                .AsNoTracking()
                .TagWith("Gun names at one location, for its kiosks' settings")
                .TagWithCallSite()
                .Where(x => x.IsActive && x.LocationId == locationId && x.CompanyId == kiosk.CompanyId)
                .Select(x => new GunNameRow(x.GunNumber, x.Name))
                .ToListAsync();

            DateTime since = DateTime.UtcNow.AddDays(-SeenWithinDays);
            bool countUnplaced = locationId == onlyLocationId;

            List<int> seen = await ctx.GameResultPlayerScores
                .AsNoTracking()
                .TagWith("Guns that have played at one location lately, to list them for naming")
                .TagWithCallSite()
                .Where(x => x.GameResult!.CompanyId == kiosk.CompanyId && x.GameResult.PlayedAtUtc >= since)
                .Where(x => x.GameResult!.Client!.LocationId == locationId || (countUnplaced && x.GameResult.Client.LocationId == null))
                .Where(x => x.GunId > 0 && x.GunId <= GunNameRules.MaxNumber)
                .Select(x => x.GunId)
                .Distinct()
                .ToListAsync();

            return Result<GunNameSheet>.Ok(new GunNameSheet
            {
                LocationId = locationId,
                LocationName = locationName,
                Guns = [.. guns
                    .Concat(seen.Where(x => !guns.Any(g => g.Number == x)).Select(x => new GunNameRow(x, string.Empty)))
                    .OrderBy(x => x.Number)]
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading the gun names for client {ClientId}", clientId);
            return Result<GunNameSheet>.Fail("The gun names couldn't be read.");
        }
    }

    public async Task<Result<bool>> SaveAsync(Guid clientId, GunNameSheet saved, GunNameSheet wanted)
    {
        try
        {
            if (wanted.LocationId is not int locationId || saved.LocationId != locationId)
            {
                return Result<bool>.Fail("The kiosk's location has changed. Reload the page and try again.");
            }

            List<GunNameRow> changed = [.. wanted.Guns
                .Select(x => x with { Name = x.Name.Trim() })
                .Where(x => x.Name != saved.NameOf(x.Number))];

            if (changed.Any(x => x.Number is < 1 or > GunNameRules.MaxNumber))
            {
                return Result<bool>.Fail($"Gun numbers go from 1 to {GunNameRules.MaxNumber}.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var kiosk = await ctx.Clients
                .AsNoTracking()
                .TagWith("Company and location of the kiosk whose gun names are being saved")
                .TagWithCallSite()
                .Where(x => x.Id == clientId)
                .Select(x => new { x.CompanyId, x.LocationId })
                .FirstOrDefaultAsync();

            if (kiosk is null)
            {
                return Result<bool>.Fail("That kiosk doesn't exist.");
            }

            // Someone may have moved it since the page opened, and these are the old location's guns.
            if ((kiosk.LocationId ?? await OnlyLocationAsync(ctx, kiosk.CompanyId)) != locationId)
            {
                return Result<bool>.Fail("The kiosk's location has changed. Reload the page and try again.");
            }

            int companyId = kiosk.CompanyId;

            // Locations aren't filtered by company, so check it's one of the kiosk's own.
            bool isTheirs = await ctx.Locations
                .AsNoTracking()
                .TagWith("Whether the location belongs to the kiosk's company, before saving its gun names")
                .TagWithCallSite()
                .AnyAsync(x => x.Id == locationId && x.CompanyId == companyId);

            if (!isTheirs)
            {
                return Result<bool>.Fail("That location doesn't exist.");
            }

            List<LaserGun> rows = await ctx.LaserGuns
                .TagWith("All gun rows at one location, cleared ones included, to update their names")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.CompanyId == companyId)
                .ToListAsync();

            DateTime now = DateTime.UtcNow;

            foreach (GunNameRow gun in changed)
            {
                LaserGun? row = rows.FirstOrDefault(x => x.GunNumber == gun.Number);

                if (gun.Name.Length == 0)
                {
                    if (row is { IsActive: true })
                    {
                        row.IsActive = false;
                        row.UpdateDate = now;
                    }

                    continue;
                }

                if (row is null)
                {
                    row = new LaserGun { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, GunNumber = gun.Number, CreateDate = now };
                    rows.Add(row);
                    ctx.LaserGuns.Add(row);
                }

                row.Name = gun.Name;
                row.IsActive = true;
                row.UpdateDate = now;
            }

            // Against what is there now, which someone else may have changed since the page opened.
            IReadOnlyDictionary<int, string> problems = GunNameRules.Problems(rows.Where(x => x.IsActive).Select(x => new GunNameRow(x.GunNumber, x.Name)));

            foreach (GunNameRow gun in changed)
            {
                if (problems.TryGetValue(gun.Number, out string? problem))
                {
                    return Result<bool>.Fail($"gun {gun.Number}: {char.ToLowerInvariant(problem[0])}{problem[1..]}");
                }
            }

            await ctx.SaveChangesAsync();
            _live.Clear();

            // The kiosk's settings page saves the names every time, changed or not.
            if (changed.Count > 0)
            {
                _hallOfFameCache.Invalidate(companyId);
            }

            _logger.LogInformation("Saved {Count} gun name(s) at location {LocationId}", changed.Count, locationId);

            return Result<bool>.Ok(true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _logger.LogWarning(ex, "Gun names at location {LocationId} were changed by someone else during a save", wanted.LocationId);
            return Result<bool>.Fail("Someone else has just changed them. Reload the page and try again.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the gun names at location {LocationId}", wanted.LocationId);
            return Result<bool>.Fail("They couldn't be saved. Try again.");
        }
    }

    private static async Task<int?> OnlyLocationAsync(ApplicationDbContext ctx, int companyId) =>
        (await GunNameLookup.OnlyLocationsAsync(ctx, [companyId])).TryGetValue(companyId, out int only) ? only : null;

    public void KioskMoved() => _live.Clear();
}
