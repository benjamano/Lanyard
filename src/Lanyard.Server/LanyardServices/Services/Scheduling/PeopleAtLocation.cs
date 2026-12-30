using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Scheduling;

// The names a shared screen at a location offers to pick from: ticking checklists on the clock-in
// tablet, and signing in on a kiosk.
public static class PeopleAtLocation
{
    public static async Task<List<TerminalChecklistPerson>> TodayAsync(ApplicationDbContext ctx, int locationId, DateTime nowUtc)
    {
        DateOnly today = RotaTime.Today(nowUtc);
        DateTime start = RotaTime.StartOfDayUtc(today);
        DateTime end = RotaTime.StartOfDayUtc(today.AddDays(1));

        // The same people ChecklistRunStore.ViewerAsync counts as on the rota - a published shift
        // here starting today, or clocked in here now - plus the location's Managers. Unlike the
        // clock-in roster, nobody drops off once their clock-in window has passed.
        List<string> onRota = await ctx.Shifts
            .AsNoTracking()
            .TagWith("Staff with a published shift at the location in the day window, for a shared screen's list of names")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.PublishedDateUtc != null && x.UserId != null && x.LocationId == locationId
                && x.StartUtc >= start && x.StartUtc < end)
            .Select(x => x.UserId!)
            .ToListAsync();

        List<string> clockedIn = await ctx.TimeEntries
            .AsNoTracking()
            .TagWith("Staff currently clocked in at the location, for a shared screen's list of names")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.LocationId == locationId && x.ClockOutUtc == null)
            .Select(x => x.UserId)
            .ToListAsync();

        List<string> managers = await SchedulingRecipients.ManagersOfLocationAsync(ctx, locationId);

        List<string> candidates = [.. onRota.Concat(clockedIn).Concat(managers)
            .Where(x => x != ApplicationDbContext.SystemDeletedUserPlaceholderId)
            .Distinct()];

        // Only the location's own people: the PIN checks and clocking in
        // all need membership, so anyone else listed here could never get past their PIN.
        List<string> userIds = await ctx.UserLocationMemberships
            .AsNoTracking()
            .TagWith("Candidates who are members of the location, for a shared screen's list of names")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && candidates.Contains(x.UserId))
            .Select(x => x.UserId)
            .Distinct()
            .ToListAsync();

        DateTimeOffset nowOffset = new(nowUtc, TimeSpan.Zero);

        List<UserProfile> users = await ctx.Users
            .AsNoTracking()
            .TagWith("Candidate accounts that are not locked out, for a shared screen's list of names")
            .TagWithCallSite()
            .Where(x => userIds.Contains(x.Id) && (x.LockoutEnd == null || x.LockoutEnd < nowOffset))
            .ToListAsync();

        HashSet<string> withPin = [.. await ctx.UserClockInPins
            .AsNoTracking()
            .TagWith("Which of the candidates have a clock-in PIN set, for a shared screen's list of names")
            .TagWithCallSite()
            .Where(x => userIds.Contains(x.UserId))
            .Select(x => x.UserId)
            .ToListAsync()];

        return [.. users
            .Select(x => new TerminalChecklistPerson(x.Id, RotaNames.Public(x), withPin.Contains(x.Id)))
            .OrderBy(x => x.DisplayName)];
    }
}
