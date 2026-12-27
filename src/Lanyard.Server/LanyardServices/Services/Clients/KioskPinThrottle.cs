using System.Collections.Concurrent;
using Lanyard.Infrastructure.DTO.Clients;

namespace Lanyard.Application.Services;

/// <summary>
/// Wrong PINs per kiosk screen, whoever's name they were tried on. Each person has a lockout of
/// their own (ClockInPinCheck); without this one, somebody could work through the list of names on
/// a screen, or lock everybody on it out. A right PIN doesn't clear it, or knowing one PIN would be
/// enough to keep guessing the others.
/// </summary>
public interface IKioskPinThrottle
{
    // When the screen takes PINs again, or null if it does now.
    DateTime? LockedUntil(KioskScreenKey screen);

    void RegisterFailure(KioskScreenKey screen);
}

public class KioskPinThrottle(TimeProvider timeProvider) : IKioskPinThrottle
{
    public const int MaxFailures = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<KioskScreenKey, Queue<DateTime>> _failures = new();

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    public DateTime? LockedUntil(KioskScreenKey screen)
    {
        if (!_failures.TryGetValue(screen, out Queue<DateTime>? failures))
        {
            return null;
        }

        lock (failures)
        {
            Forget(failures);

            return failures.Count >= MaxFailures ? failures.Peek().Add(Window) : null;
        }
    }

    public void RegisterFailure(KioskScreenKey screen)
    {
        Queue<DateTime> failures = _failures.GetOrAdd(screen, _ => new Queue<DateTime>());

        lock (failures)
        {
            Forget(failures);
            failures.Enqueue(Now);

            // Only the latest matter: the oldest of them is when the next try is allowed.
            while (failures.Count > MaxFailures)
            {
                failures.Dequeue();
            }
        }
    }

    private void Forget(Queue<DateTime> failures)
    {
        while (failures.TryPeek(out DateTime oldest) && oldest.Add(Window) <= Now)
        {
            failures.Dequeue();
        }
    }
}
