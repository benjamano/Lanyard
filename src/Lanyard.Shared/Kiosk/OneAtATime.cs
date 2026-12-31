namespace Lanyard.Shared.Kiosk;

/// <summary>
/// Runs a call that may never come back, such as one into a hardware driver, at most once at a
/// time. Asking again while it's running waits for the same answer, so a driver that hangs holds
/// on to one thread, however often it's asked.
/// </summary>
public sealed class OneAtATime<T>(Func<T> call)
{
    private readonly object _lock = new();
    private Task<T>? _running;

    public Task<T> RunAsync()
    {
        lock (_lock)
        {
            if (_running is null or { IsCompleted: true })
            {
                // A thread of its own, so a hang doesn't take one everything else shares.
                _running = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            return _running;
        }
    }
}
