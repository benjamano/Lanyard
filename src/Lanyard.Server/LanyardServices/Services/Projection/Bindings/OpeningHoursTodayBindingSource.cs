using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Projection.Bindings;

/// <summary>
/// "Open today 10:00 – 18:00" (several windows joined with commas), "Closed today", or "Closed today
/// – Christmas Day" on a day marked closed. Nothing - so
/// the fallback shows - for a kiosk with no location, or a location that has never had hours set,
/// since "Closed today" would be a guess there.
/// </summary>
public class OpeningHoursTodayBindingSource(ISystemDbContextFactory factory) : IProjectionBindingSource
{
    private readonly ISystemDbContextFactory _factory = factory;

    public string Key => ProjectionBindingKeys.OpeningHoursToday;

    public async Task<Result<string?>> ResolveAsync(ProjectionBindingContext context, CancellationToken cancellationToken)
    {
        if (context.LocationId is not int locationId)
        {
            return Result<string?>.Ok(null);
        }

        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

            // The location has to be this company's: the system context has no tenant filter.
            bool isTheirs = await ctx.Locations
                .TagWith("Whether the kiosk's location is this company's, for the opening hours text binding")
                .TagWithCallSite()
                .AnyAsync(l => l.Id == locationId && l.CompanyId == context.CompanyId && l.IsActive, cancellationToken);

            if (!isTheirs)
            {
                return Result<string?>.Ok(null);
            }

            DateOnly today = RotaTime.LocalDate(context.NowUtc);
            OpeningCalendar opening = (await ctx.OpeningCalendarsAsync([locationId], today, today, cancellationToken: cancellationToken)).For(locationId);

            return Result<string?>.Ok(Describe(opening, today));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result<string?>.Fail($"Couldn't load today's opening hours: {ex.Message}");
        }
    }

    public static string? Describe(OpeningCalendar opening, DateOnly today)
    {
        if (opening.ClosedDay(today) is RotaHoliday closed)
        {
            return $"Closed today – {closed.Name}";
        }

        if (!opening.HasHours)
        {
            return null;
        }

        List<string> windows = [.. opening.On(today).Select(h => $"{h.OpensAt:HH\\:mm} – {h.ClosesAt:HH\\:mm}")];

        return windows.Count == 0 ? "Closed today" : $"Open today {string.Join(", ", windows)}";
    }
}
