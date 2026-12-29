using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Clients;

/// <param name="Entries">Oldest first.</param>
/// <param name="KeptSinceUtc">The oldest thing known about this kiosk, or null when nothing is yet.</param>
public record KioskTimeline(List<KioskTimelineEntry> Entries, DateTime? KeptSinceUtc);

public interface IKioskTimelineService
{
    /// <summary>
    /// What happened to a kiosk between two times, at most <see cref="KioskTimelineService.MaxDays"/>
    /// days apart, including anything already going on at the start. Admins only.
    /// </summary>
    Task<Result<KioskTimeline>> GetAsync(Guid clientId, DateTime fromUtc, DateTime toUtc, bool problemsOnly = false);
}

public class KioskTimelineService(
    IDbContextFactory<ApplicationDbContext> factory,
    ITenantContext tenant,
    ISecurityService security,
    TimeProvider timeProvider,
    ILogger<KioskTimelineService> logger) : IKioskTimelineService
{
    public const int MaxDays = 7;

    // Enough either side to know what was already going on, and how it ended.
    private static readonly TimeSpan Before = TimeSpan.FromDays(1);
    private static readonly TimeSpan After = TimeSpan.FromHours(2);

    public async Task<Result<KioskTimeline>> GetAsync(Guid clientId, DateTime fromUtc, DateTime toUtc, bool problemsOnly = false)
    {
        try
        {
            if (tenant.IsSystem || tenant.CompanyId is null || !await security.IsCurrentUserInRoleAsync("Admin"))
            {
                return Result<KioskTimeline>.Fail("Only an Admin can see a kiosk's history.");
            }

            // The minute is because "until 14:30" includes all of 14:30.
            if (toUtc < fromUtc || toUtc - fromUtc > TimeSpan.FromDays(MaxDays) + TimeSpan.FromMinutes(1))
            {
                return Result<KioskTimeline>.Fail($"Choose a start before the end, and no more than {MaxDays} days apart.");
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            if (!await ctx.Clients
                .AsNoTracking()
                .TagWith("Whether a kiosk is one of the Admin's own company's, before showing its timeline")
                .TagWithCallSite()
                .AnyAsync(x => x.Id == clientId))
            {
                return Result<KioskTimeline>.Fail("Couldn't find this kiosk.");
            }

            List<KioskEvent> events = await EventsAsync(ctx, clientId, fromUtc - Before, toUtc + After);
            List<Guid> showIds = [.. events.Select(x => x.ShowId).OfType<Guid>().Distinct()];

            Dictionary<Guid, string> showNames = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("Names of the shows on a kiosk's timeline, deleted ones included")
                .TagWithCallSite()
                .Where(x => showIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name);

            DateTime? keptSince = await ctx.KioskEvents
                .AsNoTracking()
                .TagWith("When a kiosk's timeline begins")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId)
                .MinAsync(x => (DateTime?)x.AtUtc);

            IEnumerable<KioskTimelineEntry> entries = KioskTimelineBuilder.Build(events, showNames, timeProvider.GetUtcNow().UtcDateTime)
                .Where(x => x.AtUtc <= toUtc && (x.AtUtc >= fromUtc || x.UntilUtc >= fromUtc || IsStillGoing(x)))
                .Concat(await AlertsAsync(ctx, clientId, fromUtc, toUtc))
                .Concat(await SelfTestsAsync(ctx, clientId, fromUtc, toUtc))
                .Where(x => x.IsProblem || !problemsOnly)
                .OrderBy(x => x.AtUtc);

            return Result<KioskTimeline>.Ok(new KioskTimeline([.. entries], keptSince));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the timeline of kiosk {ClientId}", clientId);
            return Result<KioskTimeline>.Fail("Couldn't load this kiosk's history. Try again.");
        }
    }

    private static bool IsStillGoing(KioskTimelineEntry entry) =>
        entry is { UntilUtc: null, Kind: KioskTimelineKind.Offline or KioskTimelineKind.ServerRestarted or KioskTimelineKind.Camera };

    private static async Task<List<KioskEvent>> EventsAsync(ApplicationDbContext ctx, Guid clientId, DateTime fromUtc, DateTime toUtc)
    {
        List<KioskEvent> events = await ctx.KioskEvents
            .AsNoTracking()
            .TagWith("A kiosk's events around the period its timeline is showing")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.AtUtc >= fromUtc && x.AtUtc <= toUtc)
            .ToListAsync();

        // What each screen was showing, so the same show starting again isn't a change.
        events.AddRange(await ctx.KioskEvents
            .AsNoTracking()
            .TagWith("What each of a kiosk's screens last started and stopped before its timeline's period")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.AtUtc < fromUtc && (x.Kind == KioskEventKind.ScreenStarted || x.Kind == KioskEventKind.ScreenStopped))
            .GroupBy(x => new { x.DisplayIndex, x.Kind })
            .Select(g => g.OrderByDescending(x => x.AtUtc).First())
            .ToListAsync());

        // Whether it, or its camera, was already away, and when that ended if it was much later.
        KioskEvent?[] around =
        [
            await NearestAsync(ctx, clientId, [KioskEventKind.Connected, KioskEventKind.Disconnected], beforeUtc: fromUtc),
            await NearestAsync(ctx, clientId, [KioskEventKind.CameraLost, KioskEventKind.CameraBack], beforeUtc: fromUtc),
            await NearestAsync(ctx, clientId, [KioskEventKind.Connected], afterUtc: toUtc),
            await NearestAsync(ctx, clientId, [KioskEventKind.CameraBack], afterUtc: toUtc)
        ];

        return [.. events.Concat(around.OfType<KioskEvent>()).OrderBy(x => x.AtUtc)];
    }

    private static Task<KioskEvent?> NearestAsync(ApplicationDbContext ctx, Guid clientId, KioskEventKind[] kinds, DateTime? beforeUtc = null, DateTime? afterUtc = null)
    {
        IQueryable<KioskEvent> query = ctx.KioskEvents
            .AsNoTracking()
            .TagWith("The nearest event of some kinds just outside a kiosk's timeline's period")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && kinds.Contains(x.Kind));

        return beforeUtc is DateTime before
            ? query.Where(x => x.AtUtc < before).OrderByDescending(x => x.AtUtc).FirstOrDefaultAsync()
            : query.Where(x => x.AtUtc > afterUtc).OrderBy(x => x.AtUtc).FirstOrDefaultAsync();
    }

    private static async Task<List<KioskTimelineEntry>> AlertsAsync(ApplicationDbContext ctx, Guid clientId, DateTime fromUtc, DateTime toUtc)
    {
        var alerts = await ctx.OperationsAlerts
            .AsNoTracking()
            .TagWith("Alerts raised about a kiosk, for its timeline")
            .TagWithCallSite()
            // Going offline is on the timeline already.
            .Where(x => x.SubjectClientId == clientId && x.Type != OperationsAlertType.KioskOffline && x.RaisedAtUtc >= fromUtc && x.RaisedAtUtc <= toUtc)
            .Select(x => new { x.RaisedAtUtc, x.Title, x.Detail })
            .ToListAsync();

        return [.. alerts.Select(x => new KioskTimelineEntry(x.RaisedAtUtc, null, KioskTimelineKind.Alert, x.Title, x.Detail, true))];
    }

    private static async Task<List<KioskTimelineEntry>> SelfTestsAsync(ApplicationDbContext ctx, Guid clientId, DateTime fromUtc, DateTime toUtc)
    {
        var runs = await ctx.ClientSelfTestRuns
            .AsNoTracking()
            .TagWith("Self-tests of a kiosk, for its timeline")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.RequestedAtUtc >= fromUtc && x.RequestedAtUtc <= toUtc)
            .Select(x => new { x.RequestedAtUtc, x.Status, x.Error, x.IsNightly, Failed = x.Checks.Count(c => c.Outcome == SelfTestOutcome.Fail) })
            .ToListAsync();

        return [.. runs.Select(x =>
        {
            string test = x.IsNightly ? "Nightly self-test" : "Self-test";

            // A skip says nothing about the kiosk, so it isn't a problem.
            return x.Status == ClientSelfTestStatus.Skipped
                ? new KioskTimelineEntry(x.RequestedAtUtc, null, KioskTimelineKind.SelfTest, $"{test} skipped", x.Error, false)
                : new KioskTimelineEntry(
                    x.RequestedAtUtc, null, KioskTimelineKind.SelfTest,
                    x.Status != ClientSelfTestStatus.Completed ? $"{test} didn't finish"
                        : x.Failed == 0 ? $"{test} passed"
                        : x.Failed == 1 ? $"{test} found 1 problem" : $"{test} found {x.Failed} problems",
                    null, x.Status != ClientSelfTestStatus.Completed || x.Failed > 0);
        })];
    }
}
