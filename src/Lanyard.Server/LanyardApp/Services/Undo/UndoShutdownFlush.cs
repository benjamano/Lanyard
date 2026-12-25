using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lanyard.App.Services.Undo;

// A deploy inside someone's Undo window must not drop what they did: as the app starts to stop,
// every action still held back is carried out. Circuits and their services are still alive then.
public sealed class UndoShutdownFlush(ILogger<UndoShutdownFlush>? logger = null) : IHostedLifecycleService
{
    private readonly ConcurrentDictionary<UndoService, byte> _waiting = new();

    // Sessions with something held back or on its way through.
    public int Waiting => _waiting.Count;

    internal void Track(UndoService service) => _waiting.TryAdd(service, 0);

    internal void Forget(UndoService service) => _waiting.TryRemove(service, out _);

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        UndoService[] services = [.. _waiting.Keys];

        if (services.Length == 0)
        {
            return;
        }

        logger?.LogInformation("Carrying out what {Count} session(s) still had held back for Undo before stopping", services.Length);

        try
        {
            await Task.WhenAll(services.Select(x => x.FlushAsync())).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger?.LogWarning("Stopped before everything held back for Undo had been carried out");
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
