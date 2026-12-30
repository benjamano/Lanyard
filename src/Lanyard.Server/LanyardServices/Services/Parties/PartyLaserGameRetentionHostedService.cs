using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// Deletes for good which laser games a party played, 30 days after it finished and at every location. Only
/// that link goes: the games, their scores and the party all stay.
/// </summary>
public class PartyLaserGameRetentionHostedService(ISystemDbContextFactory factory, TimeProvider timeProvider, ILogger<PartyLaserGameRetentionHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(SweepInterval);

            do
            {
                try
                {
                    await PurgeAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Failed to delete the laser games of old parties");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>Returns how many links were deleted.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        DateTime cutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-PartyLaserGameService.KeptForDays);

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        // ExecuteDelete needs a relational provider; the EF InMemory test host would throw.
        if (!ctx.Database.IsRelational())
        {
            return 0;
        }

        int deleted = await ctx.PartyLaserGames
            .TagWith("Delete which laser games a party played, removed ones too, 30 days after it")
            .TagWithCallSite()
            .Where(x => x.PartyBooking!.EndUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation("Deleted {Count} links between laser games and parties that finished before {Cutoff:u}", deleted, cutoff);
        }

        return deleted;
    }
}
