using System.Collections.Concurrent;

namespace Lanyard.Application.Services.Dmx;

/// <summary>One press at a time on each kiosk's lights, and no double ones. Shared by everybody's screens, so a singleton.</summary>
public sealed class DmxScenePresses(TimeProvider time)
{
    // A quick second press on a tile would stop the scene the first one started.
    private static readonly TimeSpan DoublePress = TimeSpan.FromMilliseconds(500);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, long> _last = new();

    internal async Task<IDisposable> EnterAsync(Guid kioskId)
    {
        SemaphoreSlim gate = _gates.GetOrAdd(kioskId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Exit(gate);
    }

    /// <summary>Call inside the gate.</summary>
    internal bool IsDoublePress(Guid sceneId)
    {
        long now = time.GetTimestamp();

        if (_last.TryGetValue(sceneId, out long last) && time.GetElapsedTime(last, now) < DoublePress)
        {
            return true;
        }

        _last[sceneId] = now;
        return false;
    }

    private sealed class Exit(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
