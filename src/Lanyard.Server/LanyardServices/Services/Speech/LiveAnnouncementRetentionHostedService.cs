using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Speech;

/// <summary>
/// Blanks the words of live announcements once they're 30 days old (docs/DATA_RETENTION.md). The
/// plays stay, so the history still says a live announcement was made, by whom and where; only
/// what was said goes. Runs as the system across every company.
/// </summary>
public sealed class LiveAnnouncementRetentionHostedService(
    ISystemDbContextFactory factory,
    TimeProvider timeProvider,
    ILogger<LiveAnnouncementRetentionHostedService> logger) : BackgroundService
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);
    private static readonly TimeSpan Every = TimeSpan.FromHours(12);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Not straight away: start-up has enough to do.
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), timeProvider, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await BlankOldWordsAsync(stoppingToken);

            try
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Returns how many plays had their words blanked.</summary>
    public async Task<int> BlankOldWordsAsync(CancellationToken ct)
    {
        try
        {
            DateTime cutoff = timeProvider.GetUtcNow().UtcDateTime - KeepFor;

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(ct);

            List<AudioClipPlay> old = await ctx.AudioClipPlays
                .TagWith("Live announcement plays past retention, to blank their spoken words")
                .TagWithCallSite()
                .Where(x => x.Source == AudioClipPlaySource.Live && x.AnnouncementText != null && x.RequestedAtUtc < cutoff)
                .ToListAsync(ct);

            foreach (AudioClipPlay play in old)
            {
                play.AnnouncementText = null;
            }

            await ctx.SaveChangesAsync(ct);

            if (old.Count > 0)
            {
                logger.LogInformation("Blanked the words of {Count} live announcements older than {Days} days", old.Count, KeepFor.TotalDays);
            }

            return old.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to blank old live announcement words; will try again later");
            return 0;
        }
    }
}
