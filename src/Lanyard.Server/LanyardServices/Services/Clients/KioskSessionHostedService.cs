using Lanyard.Application.Services.Common;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services;

public class KioskSignInOptions
{
    public const string SectionName = "Kiosks:SignIn";

    /// <summary>How long the record of who signed in on kiosks, and what was done there, is kept. Zero or negative disables the purge.</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>Settings that couldn't be read, and what is used instead. Logged at every purge.</summary>
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    // Not RetentionOptions, which deletes nothing after a typo: the privacy page promises these are gone after 90 days.
    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        RetentionDays = settings.Number(nameof(RetentionDays), RetentionDays);
        Mistyped = settings.Mistyped;
    }
}

/// <summary>
/// Ends kiosk sign-ins nobody is there to end: left alone, page gone, or no longer allowed. Also
/// closes records left open by the last server run, and purges old ones across every company.
/// </summary>
public class KioskSessionHostedService(
    IKioskSessionService sessions,
    ISystemDbContextFactory factory,
    IOptions<KioskSignInOptions> options,
    TimeProvider timeProvider,
    ILogger<KioskSessionHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeftOpenInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTime nextRecheck = DateTime.MinValue;
        DateTime nextPurge = DateTime.MinValue;
        DateTime nextLeftOpen = DateTime.MinValue;

        try
        {
            using PeriodicTimer timer = new(SweepInterval);

            do
            {
                DateTime now = timeProvider.GetUtcNow().UtcDateTime;
                bool recheck = now >= nextRecheck;

                try
                {
                    if (recheck)
                    {
                        nextRecheck = now.Add(RecheckInterval);
                    }

                    await sessions.SweepAsync(recheck, stoppingToken);

                    if (now >= nextLeftOpen)
                    {
                        nextLeftOpen = now.Add(LeftOpenInterval);
                        await sessions.CloseLeftOpenAsync(stoppingToken);
                    }

                    if (now >= nextPurge)
                    {
                        nextPurge = now.Add(PurgeInterval);
                        await PurgeAsync(now, stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Unhandled error looking after kiosk sign-ins");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>Deletes sign-ins, and what was done on kiosks, older than the retention window. Returns the number removed.</summary>
    public async Task<int> PurgeAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        logger.LogMistyped(options.Value.Mistyped);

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

        // Done after the cutoff in a sign-in from before it goes with the sign-in.
        int deleted = await ctx.KioskActivities
            .TagWith("Delete records of what was done on kiosks older than the retention cutoff")
            .TagWithCallSite()
            .Where(x => x.AtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        deleted += await ctx.KioskSignIns
            .TagWith("Delete kiosk sign-in records older than the retention cutoff")
            .TagWithCallSite()
            .Where(x => x.StartedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation("Purged {Count} kiosk sign-in records older than {Cutoff:u}", deleted, cutoff);
        }

        return deleted;
    }
}
