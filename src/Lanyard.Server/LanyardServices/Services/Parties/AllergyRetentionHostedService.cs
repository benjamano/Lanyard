using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// Deletes the allergy notes of parties that finished over 30 days ago, whoever typed them and at
/// every location, and the requests customers typed when they booked. Nothing else about the party is touched, and the notes can't be brought back.
/// </summary>
public class AllergyRetentionHostedService(ISystemDbContextFactory factory, TimeProvider timeProvider, ILogger<AllergyRetentionHostedService> logger) : BackgroundService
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
                    logger.LogError(ex, "Failed to delete old party allergy notes");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>Returns how many parties had their notes deleted.</summary>
    public async Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        DateTime cutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-PartyPageRules.AllergyRetentionDays);

        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        // ExecuteUpdate needs a relational provider; the EF InMemory test host would throw.
        if (!ctx.Database.IsRelational())
        {
            return 0;
        }

        // The copy on the link first: if the second update fails, the next sweep finds the booking again.
        await ctx.PartyParentLinks
            .TagWith("Delete parents' allergy notes 30 days after their party")
            .TagWithCallSite()
            .Where(x => x.AllergyNotes != null && x.PartyBooking!.EndUtc < cutoff)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.AllergyNotes, (string?)null), cancellationToken);

        // Whether the party was cancelled or not, and even where requests have been switched off since.
        int requests = await ctx.PartyBookingRequests
            .TagWith("Delete requests typed when booking 30 days after the party")
            .TagWithCallSite()
            .Where(x => x.Text != null && x.PartyBooking!.EndUtc < cutoff)
            .ExecuteUpdateAsync(x => x
                .SetProperty(p => p.Text, (string?)null)
                .SetProperty(p => p.ReadUtc, (DateTime?)null)
                .SetProperty(p => p.ReadByUserId, (string?)null), cancellationToken);

        if (requests > 0)
        {
            logger.LogInformation("Deleted the typed requests of {Count} parties that finished before {Cutoff:u}", requests, cutoff);
        }

        int deleted = await ctx.PartyBookings
            .TagWith("Delete bookings' allergy notes 30 days after the party")
            .TagWithCallSite()
            .Where(x => x.AllergyNotes != null && x.EndUtc < cutoff)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.AllergyNotes, (string?)null), cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation("Deleted the allergy notes of {Count} parties that finished before {Cutoff:u}", deleted, cutoff);
        }

        return deleted;
    }
}
