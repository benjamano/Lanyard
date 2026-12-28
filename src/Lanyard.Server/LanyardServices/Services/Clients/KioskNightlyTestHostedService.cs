using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace Lanyard.Application.Services.Clients;

/// <summary>
/// Every minute, starts the nightly self-tests that are due (see <see cref="NightlySelfTestSchedule"/>).
/// One waits for a kiosk that's in use or away, and is listed as skipped after an hour of that.
/// Runs as the system tenant because it isn't acting for anyone signed in.
/// </summary>
public class KioskNightlyTestHostedService(
    ISystemDbContextFactory factory,
    IKioskSelfTestExecutor executor,
    IClientDiagnosticsStore diagnostics,
    IMusicPlayerService music,
    IAudioClipPlaybackService clips,
    ILaserGameStatusStore laserGames,
    IPacketCaptureStore recordings,
    TimeProvider timeProvider,
    ILogger<KioskNightlyTestHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    // A box switched off in the middle of a game never says the game ended.
    private static readonly TimeSpan LongestGame = TimeSpan.FromHours(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(SweepInterval, timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunSweepAsync(SignalRControlHub.ConnectedIds, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Nightly self-test sweep failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>
    /// One look at every kiosk with a nightly test. Public so tests can run it without the timer, with
    /// their own set of connected hub connections. Returns how many tests ran or were skipped.
    /// </summary>
    public async Task<int> RunSweepAsync(IReadOnlyCollection<string> connectedIds, CancellationToken cancellationToken = default)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        List<Client> kiosks;
        Dictionary<Guid, DateTime> lastRestarts = [];

        await using (ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken))
        {
            kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("Kiosks that test themselves every night, to see which are due")
                .TagWithCallSite()
                .Where(x => x.NightlyTestEnabled && ctx.Companies.Any(c => c.Id == x.CompanyId && c.IsActive && !c.IsDemo))
                .ToListAsync(cancellationToken);

            List<Guid> needRestart = [.. kiosks.Where(NightlySelfTestSchedule.NeedsLastRestart).Select(x => x.Id)];

            if (needRestart.Count > 0)
            {
                DateTime since = now.AddDays(-1);

                // The first of the night: Windows restarting it again soon after isn't another night.
                lastRestarts = await ctx.KioskEvents
                    .AsNoTracking()
                    .TagWith("When kiosks last had their scheduled restart, for their nightly self-tests")
                    .TagWithCallSite()
                    .Where(x => needRestart.Contains(x.ClientId) && x.Kind == KioskEventKind.PcRestarted && x.Cause == KioskEventCause.Scheduled && x.AtUtc >= since)
                    .GroupBy(x => x.ClientId)
                    .Select(x => new { x.Key, At = x.Min(e => e.AtUtc) })
                    .ToDictionaryAsync(x => x.Key, x => x.At, cancellationToken);
            }
        }

        List<(Client Kiosk, DateTime? Due)> due = [.. kiosks
            .Select(x => (x, NightlySelfTestSchedule.LatestDueUtc(x, lastRestarts.TryGetValue(x.Id, out DateTime at) ? at : null, now)))
            .Where(x => NightlySelfTestSchedule.Decide(x.Item2, x.x.NightlyTestHandledUtc, NightlySelfTestBlock.None, now) != NightlySelfTestStep.None)];

        if (due.Count == 0)
        {
            return 0;
        }

        HashSet<int> playing = await LocationsPlayingAsync(now, cancellationToken);

        // Side by side: one with several cameras can take two minutes.
        bool[] done = await Task.WhenAll(due.Select(x => HandleAsync(x.Kiosk, x.Due!.Value, connectedIds, playing, now, cancellationToken)));

        return done.Count(x => x);
    }

    private async Task<bool> HandleAsync(Client kiosk, DateTime due, IReadOnlyCollection<string> connectedIds, HashSet<int> playing, DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            NightlySelfTestBlock block = BlockOf(kiosk, connectedIds, playing, now);
            bool holding = false;

            if (block == NightlySelfTestBlock.None && !(holding = diagnostics.TryBeginSelfTest(kiosk.Id, out _)))
            {
                block = NightlySelfTestBlock.OtherSelfTest;
            }

            try
            {
                NightlySelfTestStep step = NightlySelfTestSchedule.Decide(due, kiosk.NightlyTestHandledUtc, block, now);

                // Before it starts, so one that goes wrong can't beep again every minute.
                if (step == NightlySelfTestStep.Wait || !await ClaimAsync(kiosk, due, cancellationToken))
                {
                    return false;
                }

                if (step == NightlySelfTestStep.Skip)
                {
                    await executor.RecordSkippedAsync(kiosk, NightlySelfTestSchedule.Reason(block));
                }
                else if (!SelfTestPicks.IsSupportedBy(kiosk.ReportedClientVersion))
                {
                    await executor.RecordSkippedAsync(kiosk, $"The kiosk needs version {SelfTestPicks.MinimumClientVersion}");
                }
                else
                {
                    await executor.RunAsync(kiosk, kiosk.NightlyTestParts, requestedByUserId: null, isNightly: true, cancellationToken);
                }

                return true;
            }
            finally
            {
                if (holding)
                {
                    diagnostics.EndSelfTest(kiosk.Id);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The nightly self-test of client {ClientId} failed", kiosk.Id);
            return false;
        }
    }

    private NightlySelfTestBlock BlockOf(Client kiosk, IReadOnlyCollection<string> connectedIds, HashSet<int> playing, DateTime now)
    {
        if (kiosk.MostRecentConnectionId is not string connection || !connectedIds.Contains(connection)
            || now - kiosk.LastLogin < NightlySelfTestSchedule.SettledAfter)
        {
            return NightlySelfTestBlock.Offline;
        }

        if (IsPlaying(kiosk.Id, now) || (kiosk.LocationId is int location && playing.Contains(location)))
        {
            return NightlySelfTestBlock.LaserGame;
        }

        // One from before it last connected was cut off by a restart, and never says it finished.
        if (clips.GetNowPlaying(kiosk.Id) is AudioClipNowPlaying clip && clip.StartedUtc >= kiosk.LastLogin)
        {
            return NightlySelfTestBlock.Announcement;
        }

        if (music.GetCurrentPlaybackState(kiosk.Id) == PlaybackState.Playing)
        {
            return NightlySelfTestBlock.Music;
        }

        // A finished replay only leaves its scores up, until the next game.
        return recordings.GetState(kiosk.Id)?.Mode is PacketCaptureMode.Recording or PacketCaptureMode.Downloading or PacketCaptureMode.Replaying
            ? NightlySelfTestBlock.Recording
            : NightlySelfTestBlock.None;
    }

    private bool IsPlaying(Guid clientId, DateTime now) =>
        laserGames.TryGetStatus(clientId, out LaserGameStatusDTO? status)
        && status is { Status: GameStatus.InGame or GameStatus.GetReady, IsReplay: false }
        && now - (laserGames.TryGetGameStart(clientId, out DateTime started) ? started : status.LastUpdateUtc) <= LongestGame;

    // A light flash or a beep would be noticed in the arena, whichever kiosk there reads the game.
    private async Task<HashSet<int>> LocationsPlayingAsync(DateTime now, CancellationToken cancellationToken)
    {
        List<Guid> playing = [.. laserGames.GetAllStatuses().Keys.Where(x => IsPlaying(x, now))];

        if (playing.Count == 0)
        {
            return [];
        }

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        return [.. await ctx.Clients
            .AsNoTracking()
            .TagWith("Locations with a laser game on, which hold up their kiosks' nightly self-tests")
            .TagWithCallSite()
            .Where(x => playing.Contains(x.Id) && x.LocationId != null)
            .Select(x => x.LocationId!.Value)
            .ToListAsync(cancellationToken)];
    }

    // False when it was turned off, changed or done in the meantime.
    private async Task<bool> ClaimAsync(Client kiosk, DateTime due, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        Client? row = await ctx.Clients
            .TagWith("Client by id, tracked to note its nightly self-test as done with")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == kiosk.Id, cancellationToken);

        if (row is not { NightlyTestEnabled: true } || row.NightlyTestHandledUtc >= due || row.NightlyTestParts != kiosk.NightlyTestParts)
        {
            return false;
        }

        row.NightlyTestHandledUtc = due;
        await ctx.SaveChangesAsync(cancellationToken);

        return true;
    }
}
