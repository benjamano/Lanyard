using System.Collections.Concurrent;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>
/// One lock per show, held while its revisions change: saving or discarding the draft, publishing,
/// and converting it from old steps. Without it, a publish and a conversion racing on the same show
/// both try to leave one live Published revision and one of them fails on the unique index.
/// A singleton, so the scoped <see cref="ShowService"/> and the singleton conversion share it.
/// </summary>
public sealed class ShowLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> AcquireAsync(Guid showId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = _locks.GetOrAdd(showId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
