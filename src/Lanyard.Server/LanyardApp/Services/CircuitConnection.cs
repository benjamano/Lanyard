using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Lanyard.App.Services;

public interface ICircuitConnection
{
    // Completes at once while the browser is there, else when it's back.
    Task WhenConnectedAsync(CancellationToken cancellationToken);
}

// Whether this page's browser is there. When it goes, the server keeps the page running for a few
// minutes in case it comes back, and calls into the browser hang. One per circuit.
public sealed class CircuitConnection : CircuitHandler, ICircuitConnection
{
    private readonly object _lock = new();

    // Set while the browser is away; completed when it's back.
    private TaskCompletionSource? _back;

    public Task WhenConnectedAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _back?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
        }
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _back ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _back?.TrySetResult();
            _back = null;
        }

        return Task.CompletedTask;
    }
}
