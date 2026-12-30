using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>Looks after the pages open on kiosks, about once a minute.</summary>
public class KioskPageHostedService(IKioskPageService pages, KioskPageTimes times, TimeProvider timeProvider, ILogger<KioskPageHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(times.CheckEvery, timeProvider);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await pages.CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Couldn't check the pages open on kiosks");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }
}
