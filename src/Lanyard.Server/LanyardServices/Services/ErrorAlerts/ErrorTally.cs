using Microsoft.Extensions.Options;

namespace Lanyard.Application.Services.ErrorAlerts;

// MostCommon is the kind of exception seen most ("PostgresException"), or null if none had one.
public record ErrorCount(int Count, string? MostCommon);

// Counts the errors logged by this copy of the server in the last few minutes. It keeps only when each
// happened and what kind of exception it was, never the message: messages can hold names and bookings.
//
// In memory, so a restart starts again from nought.
public class ErrorTally(IOptions<ErrorAlertOptions> options, TimeProvider timeProvider)
{
    // A flood of errors mustn't use up the memory as well.
    public const int Most = 10_000;

    private static readonly AsyncLocal<bool> NotCounting = new();

    private readonly TimeSpan _window = options.Value.Window;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly Lock _gate = new();
    private readonly Queue<(DateTimeOffset At, string? Kind)> _errors = new();

    // Errors logged by whatever runs inside this, on any thread, aren't counted. Used while sending an
    // alert, so that a failing alert can't set off another.
    public static IDisposable DoNotCount()
    {
        bool before = NotCounting.Value;
        NotCounting.Value = true;

        return new CountAgain(before);
    }

    public void Add(Exception? exception)
    {
        if (NotCounting.Value)
        {
            return;
        }

        string? kind = (exception is AggregateException { InnerException: Exception inner } ? inner : exception)?.GetType().Name;

        lock (_gate)
        {
            DropOld();

            if (_errors.Count == Most)
            {
                _errors.Dequeue();
            }

            _errors.Enqueue((_timeProvider.GetUtcNow(), kind));
        }
    }

    public ErrorCount Read()
    {
        lock (_gate)
        {
            DropOld();

            string? mostCommon = _errors
                .Where(x => x.Kind is not null)
                .GroupBy(x => x.Kind)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .FirstOrDefault()?.Key;

            return new ErrorCount(_errors.Count, mostCommon);
        }
    }

    private void DropOld()
    {
        DateTimeOffset oldest = _timeProvider.GetUtcNow() - _window;

        while (_errors.TryPeek(out (DateTimeOffset At, string? Kind) error) && error.At <= oldest)
        {
            _errors.Dequeue();
        }
    }

    private sealed class CountAgain(bool before) : IDisposable
    {
        public void Dispose() => NotCounting.Value = before;
    }
}
