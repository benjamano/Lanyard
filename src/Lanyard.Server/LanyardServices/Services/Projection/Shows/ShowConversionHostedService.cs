using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// Once at startup, turns every projection program that isn't a show yet into one, so screens and
/// the editor find a published revision. Anything it misses (or a program created by the old editor
/// later) is converted on demand by <see cref="IShowConversionService.EnsureConvertedAsync"/>.
/// </summary>
public sealed class ShowConversionHostedService(IShowConversionService conversion, ILogger<ShowConversionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var result = await conversion.ConvertAllMissingAsync(stoppingToken);

            if (!result.IsSuccess)
            {
                logger.LogWarning("Converting projection programs into shows failed: {Error}", result.Error);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Converting projection programs into shows failed");
        }
    }
}
