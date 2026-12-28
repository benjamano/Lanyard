using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.Clients;

public class KioskTimelineOptions
{
    public const string SectionName = "Kiosks:Timeline";

    /// <summary>How long a kiosk's timeline is kept. Zero or negative disables the purge.</summary>
    public int RetentionDays { get; set; } = 90;
}

/// <summary>
/// Saves what <see cref="KioskEventLog"/> collects, a few seconds' worth at a time, and purges it
/// past its retention. Runs as the system tenant because it isn't acting for anyone signed in;
/// each event takes its company from its kiosk.
/// </summary>
public class KioskEventHostedService(
    KioskEventLog events,
    IProjectionProgramRunnerService shows,
    ISystemDbContextFactory factory,
    IOptions<KioskTimelineOptions> options,
    TimeProvider timeProvider,
    ILogger<KioskEventHostedService> logger) : BackgroundService
{
    private const int BatchSize = 200;

    // How late after its set time a scheduled restart can still be the reason the PC restarted.
    private static readonly TimeSpan ScheduledRestartLeeway = TimeSpan.FromMinutes(20);

    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(12);

    // Its own, not the stopping token: a save has already taken its events off the queue, so stopping
    // it halfway would lose them.
    private readonly CancellationTokenSource _saving = new();

    /// <summary>
    /// How long a save under way and the last one have between them once the server is stopping. Well
    /// inside the host's 30 seconds, which every other service shares. Settable for the tests.
    /// </summary>
    public TimeSpan LastSaveLimit { get; set; } = TimeSpan.FromSeconds(5);

    // Once the host's time is up. Kiosks that reconnect while the server is closing can use all of it
    // before this is asked to stop, and what they did last is still worth the moment it takes to save.
    private static readonly TimeSpan OutOfTimeLimit = TimeSpan.FromSeconds(1);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        shows.OnProgramStarted += events.ScreenStarted;
        shows.OnProgramStopped += events.ScreenStopped;

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTime nextPurge = DateTime.MinValue;

        try
        {
            using PeriodicTimer timer = new(SaveInterval);

            do
            {
                try
                {
                    await SaveAsync(_saving.Token);

                    DateTime now = timeProvider.GetUtcNow().UtcDateTime;

                    if (now >= nextPurge)
                    {
                        nextPurge = now.Add(PurgeInterval);
                        await PurgeAsync(now, stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Unhandled error keeping kiosk timelines");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        shows.OnProgramStarted -= events.ScreenStarted;
        shows.OnProgramStopped -= events.ScreenStopped;

        _saving.CancelAfter(LastSaveLimit);
        await using CancellationTokenRegistration outOfTime = cancellationToken.Register(() => _saving.CancelAfter(OutOfTimeLimit));

        await base.StopAsync(cancellationToken);

        try
        {
            // The kiosks being let go by this shutdown.
            await SaveAsync(_saving.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't save the last kiosk events before stopping");
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _saving.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Saves everything collected so far. Returns the number of events saved.</summary>
    public async Task<int> SaveAsync(CancellationToken cancellationToken)
    {
        int saved = 0;
        List<KioskEvent> batch = [];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            batch.Clear();

            while (batch.Count < BatchSize && events.Events.TryRead(out KioskEvent? next))
            {
                batch.Add(next);
            }

            if (batch.Count == 0)
            {
                break;
            }

            saved += await SaveBatchAsync(batch, cancellationToken);
        }

        if (events.TakeDropped() is long dropped and > 0)
        {
            logger.LogWarning("{Count} kiosk events weren't kept: they came in faster than they could be saved", dropped);
        }

        return saved;
    }

    private async Task<int> SaveBatchAsync(List<KioskEvent> batch, CancellationToken cancellationToken)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

            List<Guid> ids = [.. batch.Select(x => x.ClientId).Distinct()];

            var kiosks = await ctx.Clients
                .AsNoTracking()
                .TagWith("The company and restart schedule of the kiosks whose timeline events are being saved")
                .TagWithCallSite()
                .Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.CompanyId, x.AutoRestartEnabled, x.AutoRestartTimeOfDay })
                .ToDictionaryAsync(x => x.Id, cancellationToken);

            int added = 0;

            foreach (KioskEvent entry in batch)
            {
                // Deleted since, or never a kiosk.
                if (!kiosks.TryGetValue(entry.ClientId, out var kiosk))
                {
                    continue;
                }

                entry.CompanyId = kiosk.CompanyId;

                if (entry is { Kind: KioskEventKind.PcRestarted, Cause: null } && kiosk.AutoRestartEnabled && IsScheduled(entry.AtUtc, kiosk.AutoRestartTimeOfDay))
                {
                    entry.Cause = KioskEventCause.Scheduled;
                }

                ctx.KioskEvents.Add(entry);
                added++;
            }

            await ctx.SaveChangesAsync(cancellationToken);

            return added;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("{Count} kiosk events weren't saved before the server stopped", batch.Count);
            throw;
        }
        catch (Exception ex)
        {
            // Not tried again: a database that's struggling doesn't need a growing pile of these.
            logger.LogError(ex, "Couldn't save {Count} kiosk events", batch.Count);
            return 0;
        }
    }

    // TimeOnly subtraction wraps, so a 23:55 restart that's back at 00:05 still counts.
    private static bool IsScheduled(DateTime atUtc, TimeOnly timeOfDay) => RotaTime.LocalTime(atUtc) - timeOfDay <= ScheduledRestartLeeway;

    /// <summary>Deletes events older than the retention window. Returns the number removed.</summary>
    public async Task<int> PurgeAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        int retentionDays = options.Value.RetentionDays;

        if (retentionDays <= 0)
        {
            return 0;
        }

        DateTime cutoff = utcNow.AddDays(-retentionDays);

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        // ExecuteDelete needs a relational provider; the integration tests run on EF InMemory.
        if (!ctx.Database.IsRelational())
        {
            return 0;
        }

        int deleted = await ctx.KioskEvents
            .TagWith("Delete kiosk timeline events older than the retention cutoff")
            .TagWithCallSite()
            .Where(x => x.AtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation("Purged {Count} kiosk timeline events older than {Cutoff:u}", deleted, cutoff);
        }

        return deleted;
    }
}
