using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>
/// The hardware self-test an Admin runs on a kiosk, and the settings of the nightly one. Follows
/// <see cref="ClientDiagnosticsService"/>: only a kiosk that is connected right now, through a
/// SignalR client result. Unlike log tails, the results hold no personal data, so they are stored
/// (and purged by <see cref="KioskSelfTestRetentionHostedService"/>).
/// </summary>
/// <remarks>
/// The page is Admin-only, but this checks again rather than trusting it: a caller with no signed-in
/// user runs as the unfiltered system tenant, which would reach every company's kiosks. The kiosk is
/// only ever resolved through the tenant-filtered <see cref="IClientService.GetClientFromIdAsync"/>,
/// never the connection-id cache, which isn't filtered.
/// </remarks>
public class KioskSelfTestService(
    IClientService clientService,
    IKioskSelfTestExecutor executor,
    IClientDiagnosticsStore store,
    IDbContextFactory<ApplicationDbContext> factory,
    ITenantContext tenant,
    ISecurityService securityService,
    TimeProvider timeProvider,
    ILogger<KioskSelfTestService> logger) : IKioskSelfTestService
{
    public const int MaxHistory = 50;

    private const string NotAllowed = "Only an Admin can run a kiosk self-test.";
    public const string NothingPicked = "Pick at least one thing to test";
    private const string NotFound = "Couldn't find this kiosk.";

    private readonly IClientService _clientService = clientService;
    private readonly IKioskSelfTestExecutor _executor = executor;
    private readonly IClientDiagnosticsStore _store = store;
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly ITenantContext _tenant = tenant;
    private readonly ISecurityService _securityService = securityService;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<KioskSelfTestService> _logger = logger;

    public async Task<Result<KioskSelfTestRunView>> RunAsync(Guid clientId, SelfTestParts parts)
    {
        parts = SelfTestPicks.Clean(parts);

        if (parts == SelfTestParts.None)
        {
            return Result<KioskSelfTestRunView>.Fail(NothingPicked);
        }

        try
        {
            if (!await IsSignedInAdminAsync())
            {
                return Result<KioskSelfTestRunView>.Fail(NotAllowed);
            }

            Result<string> userIdResult = await _securityService.GetCurrentUserIdAsync();

            if (!userIdResult.IsSuccess)
            {
                return Result<KioskSelfTestRunView>.Fail(NotAllowed);
            }

            Result<Client?> clientResult = await _clientService.GetClientFromIdAsync(clientId);

            if (!clientResult.IsSuccess || clientResult.Data == null)
            {
                return Result<KioskSelfTestRunView>.Fail(NotFound);
            }

            Client client = clientResult.Data;

            Result<bool> connectedResult = await _clientService.IsClientConnectedAsync(clientId);

            if (!connectedResult.IsSuccess)
            {
                return Result<KioskSelfTestRunView>.Fail(connectedResult.Error!);
            }

            // MostRecentConnectionId outlives the connection, so an invoke on it would just time out.
            if (!connectedResult.Data || string.IsNullOrEmpty(client.MostRecentConnectionId))
            {
                return Result<KioskSelfTestRunView>.Fail("This kiosk isn't connected right now.");
            }

            // One that can't be asked for part of a test would run all of it and beep.
            if (!SelfTestPicks.IsSupportedBy(client.ReportedClientVersion))
            {
                return Result<KioskSelfTestRunView>.Fail($"Update this kiosk first. Self-tests need version {SelfTestPicks.MinimumClientVersion}.");
            }

            if (!_store.TryBeginSelfTest(clientId, out string? busyReason))
            {
                return Result<KioskSelfTestRunView>.Fail(busyReason!);
            }

            try
            {
                ClientSelfTestRun run = await _executor.RunAsync(client, parts, userIdResult.Data, isNightly: false);

                return await LoadRunAsync(run.Id) is KioskSelfTestRunView view
                    ? Result<KioskSelfTestRunView>.Ok(view)
                    : Result<KioskSelfTestRunView>.Fail("The self-test ran but its result couldn't be read back.");
            }
            finally
            {
                _store.EndSelfTest(clientId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error running a self-test on client {ClientId}", clientId);
            return Result<KioskSelfTestRunView>.Fail($"Failed to run the self-test: {ex.Message}");
        }
    }

    public async Task<Result<List<KioskSelfTestRunView>>> GetHistoryAsync(Guid clientId, int take = 10)
    {
        try
        {
            if (!await IsSignedInAdminAsync())
            {
                return Result<List<KioskSelfTestRunView>>.Fail(NotAllowed);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            // Tenant-filtered: another company's kiosk simply has no runs.
            List<ClientSelfTestRun> runs = await ctx.ClientSelfTestRuns
                .AsNoTracking()
                .TagWith("Recent self-test runs for one kiosk, newest first, for the history list")
                .TagWithCallSite()
                .Include(x => x.Checks)
                .Include(x => x.RequestedByUser)
                .Where(x => x.ClientId == clientId)
                .OrderByDescending(x => x.RequestedAtUtc)
                .Take(Math.Clamp(take, 1, MaxHistory))
                .ToListAsync();

            return Result<List<KioskSelfTestRunView>>.Ok(runs.Select(ToView).ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading self-test history for client {ClientId}", clientId);
            return Result<List<KioskSelfTestRunView>>.Fail($"Failed to load the self-test history: {ex.Message}");
        }
    }

    public async Task<Result<bool>> SetNightlyAsync(Guid clientId, KioskNightlyTestChoices choices)
    {
        SelfTestParts parts = SelfTestPicks.Clean(choices.Parts);

        if (choices.Enabled && parts == SelfTestParts.None)
        {
            return Result<bool>.Fail(NothingPicked);
        }

        try
        {
            if (!await IsSignedInAdminAsync())
            {
                return Result<bool>.Fail("Only an Admin can change the nightly self-test.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Client? client = await ctx.Clients
                .TagWith("Client by id, tracked to change its nightly self-test")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId);

            if (client == null)
            {
                return Result<bool>.Fail(NotFound);
            }

            bool turnedOff = client.NightlyTestEnabled && !choices.Enabled;

            client.NightlyTestEnabled = choices.Enabled;
            client.NightlyTestAfterRestart = choices.AfterRestart;
            client.NightlyTestTime = choices.Time;
            client.NightlyTestParts = parts;

            // The next one, not one from earlier tonight.
            client.NightlyTestHandledUtc = _timeProvider.GetUtcNow().UtcDateTime;

            await ctx.SaveChangesAsync();

            _logger.LogInformation("Set the nightly self-test of client {ClientId}: enabled {Enabled}, after restart {AfterRestart}, time {Time}, {Parts}",
                clientId, choices.Enabled, choices.AfterRestart, choices.Time, parts);

            if (turnedOff)
            {
                await _executor.ClearAlertAsync(client);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting the nightly self-test of client {ClientId}", clientId);
            return Result<bool>.Fail($"Failed to save the nightly self-test: {ex.Message}");
        }
    }

    private async Task<KioskSelfTestRunView?> LoadRunAsync(Guid runId)
    {
        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

        ClientSelfTestRun? run = await ctx.ClientSelfTestRuns
            .AsNoTracking()
            .TagWith("One kiosk self-test run with its results, to show after it runs")
            .TagWithCallSite()
            .Include(x => x.Checks)
            .Include(x => x.RequestedByUser)
            .FirstOrDefaultAsync(x => x.Id == runId);

        return run == null ? null : ToView(run);
    }

    private async Task<bool> IsSignedInAdminAsync()
    {
        // A system caller (no signed-in user) sees every company: never let one through.
        if (_tenant.IsSystem || _tenant.CompanyId == null)
        {
            return false;
        }

        return await _securityService.IsCurrentUserInRoleAsync("Admin");
    }

    public static KioskSelfTestRunView ToView(ClientSelfTestRun run)
    {
        List<KioskSelfTestGroupView> groups = run.Checks
            .OrderBy(x => x.SortOrder)
            .GroupBy(x => SelfTestCheckKeys.GroupOf(x.Key))
            .OrderBy(g => KioskSelfTestCatalogue.GroupOrder(g.Key))
            .Select(g => new KioskSelfTestGroupView
            {
                Group = g.Key,
                Title = KioskSelfTestCatalogue.GroupTitle(g.Key),
                Checks = g.Select(c => new KioskSelfTestCheckView
                {
                    Key = c.Key,
                    Title = KioskSelfTestCatalogue.Title(c.Key),
                    Outcome = c.Outcome,
                    Code = c.Code,
                    Detail = c.Detail,
                    Hint = KioskSelfTestCatalogue.Hint(c.Key, c.Outcome, c.Code)
                }).ToList()
            })
            .ToList();

        return new KioskSelfTestRunView
        {
            Id = run.Id,
            ClientId = run.ClientId,
            RequestedAtUtc = run.RequestedAtUtc,
            CompletedAtUtc = run.CompletedAtUtc,
            RequestedByName = DisplayName(run.RequestedByUser),
            Status = run.Status,
            Error = run.Error,
            ClientVersion = run.ClientVersion,
            FlashRequested = run.FlashRequested,
            IsNightly = run.IsNightly,
            Parts = run.Parts,
            Groups = groups
        };
    }

    private static string? DisplayName(UserProfile? user)
    {
        if (user == null)
        {
            return null;
        }

        string name = $"{user.FirstName} {user.LastName}".Trim();

        return name.Length > 0 ? name : user.Email ?? user.UserName;
    }
}
