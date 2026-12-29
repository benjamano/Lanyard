using Lanyard.Infrastructure.Enum;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services;

/// <summary>
/// The locations that conditions name, for automations, dashboard widgets and show scenes. Not
/// company-filtered: AutomationConditionEvaluator checks each belongs to the right company.
/// </summary>
public static class AutomationLocations
{
    // A deactivated location is left out, so its conditions fail closed as "no longer exists".
    public static async Task<Dictionary<int, AutomationLocationInfo>> LoadAsync(ApplicationDbContext ctx, IReadOnlyCollection<int> ids, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var locations = await ctx.Locations
            .AsNoTracking()
            .TagWith("Active locations named in conditions, with their company and name")
            .TagWithCallSite()
            .Where(l => ids.Contains(l.Id) && l.IsActive)
            .Select(l => new { l.Id, l.CompanyId, l.Name })
            .ToListAsync(cancellationToken);

        Dictionary<int, OpeningCalendar> openings = await ctx.OpeningCalendarsAsync(
            locations.Select(x => x.Id), RotaTime.Today(nowUtc), cancellationToken: cancellationToken);

        return locations.ToDictionary(l => l.Id, l => new AutomationLocationInfo(l.CompanyId, l.Name, openings.For(l.Id)));
    }
}
