using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Lanyard.Shared.Kiosk;

/// <summary>
/// What a kiosk tells the server each time it connects: what the music is doing, then which
/// screens, sound outputs, lighting adapters and so on it has.
/// </summary>
/// <remarks>
/// The music goes first and has to be acknowledged, because a server that has just restarted
/// can't pick the next song until it knows the kiosk's queue. Then the kiosk is ready, whatever
/// its equipment does. It used to be ready only after every list had gone, so a lighting adapter
/// whose driver never answered left the music stopping at the end of every song.
///
/// Each list has a time limit. One that runs past it is named in the log and left to finish by
/// itself, and isn't started again until it has, so a hung driver costs one thread rather than one
/// for every reconnect. A list that finishes late still goes to the server, on whichever connection
/// the kiosk has by then.
/// </remarks>
public sealed class KioskStatusReport
{
    /// <summary>One list to send. <paramref name="Name"/> is how the log refers to it.</summary>
    public sealed record Step(string Name, Func<Task> Send);

    private sealed record Attempt(Task Work, long Started);

    public static readonly TimeSpan DefaultStepLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);

    private readonly Func<Task> _sendMusic;
    private readonly IReadOnlyList<Step> _equipment;
    private readonly Action _ready;
    private readonly ILogger _logger;
    private readonly TimeSpan _stepLimit;
    private readonly TimeSpan _retryDelay;

    private readonly object _lock = new();

    // Goes up with every connection made or lost, so work for an old one knows it's out of date.
    private long _connection;

    // The last start of each list that hadn't finished when somebody last looked.
    private readonly Dictionary<string, Attempt> _running = [];

    /// <param name="sendMusic">Finishes once the server has acknowledged what the music is doing.</param>
    /// <param name="ready">Called once per connection, when the server can be told a song ended.</param>
    public KioskStatusReport(
        Func<Task> sendMusic, IReadOnlyList<Step> equipment, Action ready, ILogger logger,
        TimeSpan? stepLimit = null, TimeSpan? retryDelay = null)
    {
        _sendMusic = sendMusic;
        _equipment = equipment;
        _ready = ready;
        _logger = logger;
        _stepLimit = stepLimit ?? DefaultStepLimit;
        _retryDelay = retryDelay ?? DefaultRetryDelay;
    }

    /// <summary>The connection was lost, so nothing still being sent for it counts.</summary>
    public void Disconnected()
    {
        lock (_lock)
        {
            _connection++;
        }
    }

    /// <summary>Sends everything on a new connection. Never throws, and always finishes.</summary>
    public async Task SendAsync()
    {
        long connection;

        lock (_lock)
        {
            connection = ++_connection;
        }

        Task music = SendMusicAsync(connection);

        if (!await FinishesWithinAsync(music, _stepLimit) && IsCurrent(connection))
        {
            _logger.LogWarning("The server hasn't acknowledged what the music is doing after {Seconds:0.#}s. Until it does, it can't be told that a song ended",
                _stepLimit.TotalSeconds);
        }

        foreach (Step step in _equipment)
        {
            if (!IsCurrent(connection))
            {
                return;
            }

            await SendStepAsync(step, connection);
        }
    }

    private bool IsCurrent(long connection)
    {
        lock (_lock)
        {
            return _connection == connection;
        }
    }

    // Until the server has it or the connection has gone. A slow server is waited for, however long
    // it takes: sending it all again meanwhile would later tell it an old song is still playing.
    private async Task SendMusicAsync(long connection)
    {
        while (IsCurrent(connection))
        {
            try
            {
                await Task.Run(_sendMusic);
                MarkReady(connection);
                return;
            }
            catch (Exception ex)
            {
                if (!IsCurrent(connection))
                {
                    return;
                }

                _logger.LogWarning(ex, "Couldn't tell the server what the music is doing. Trying again in {RetrySeconds}s; until then it can't be told that a song ended", _retryDelay.TotalSeconds);
            }

            await Task.Delay(_retryDelay);
        }
    }

    private void MarkReady(long connection)
    {
        // Under the lock, so a connection lost now can't be marked ready after it was marked lost.
        lock (_lock)
        {
            if (_connection != connection)
            {
                return;
            }

            try
            {
                _ready();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't carry on after sending the kiosk's status");
            }
        }
    }

    private async Task SendStepAsync(Step step, long connection)
    {
        Attempt? earlier;

        lock (_lock)
        {
            earlier = _running.GetValueOrDefault(step.Name);
        }

        if (earlier is { Work.IsCompleted: false })
        {
            // Started on an earlier connection. If it's only slow, send this list again after it,
            // because what it sends may have been lost with that connection.
            TimeSpan left = _stepLimit - Stopwatch.GetElapsedTime(earlier.Started);

            if (left <= TimeSpan.Zero || !await FinishesWithinAsync(earlier.Work, left))
            {
                _logger.LogWarning("Sending {Step} to the server is still stuck after {Seconds:0}s. Carrying on without it",
                    step.Name, Stopwatch.GetElapsedTime(earlier.Started).TotalSeconds);
                return;
            }

            if (!IsCurrent(connection))
            {
                return;
            }
        }

        Attempt attempt = new(Task.Run(step.Send), Stopwatch.GetTimestamp());

        lock (_lock)
        {
            _running[step.Name] = attempt;
        }

        if (!await FinishesWithinAsync(attempt.Work, _stepLimit))
        {
            _logger.LogWarning("Sending {Step} to the server got stuck: nothing after {Seconds:0.#}s. Carrying on without it",
                step.Name, _stepLimit.TotalSeconds);
            _ = LogWhenFinishedAsync(step.Name, attempt);
            return;
        }

        if (attempt.Work.Exception is AggregateException failure)
        {
            _logger.LogError(failure.InnerException, "Couldn't send {Step} to the server", step.Name);
        }
    }

    // Finished either way: failing counts, and is looked at by the caller.
    private static async Task<bool> FinishesWithinAsync(Task work, TimeSpan limit)
    {
        await Task.WhenAny(work, Task.Delay(limit));
        return work.IsCompleted;
    }

    private async Task LogWhenFinishedAsync(string name, Attempt attempt)
    {
        try
        {
            await attempt.Work;
            _logger.LogInformation("Sending {Step} to the server finished after {Seconds:0}s", name, Stopwatch.GetElapsedTime(attempt.Started).TotalSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sending {Step} to the server finished after {Seconds:0}s, but failed", name, Stopwatch.GetElapsedTime(attempt.Started).TotalSeconds);
        }
    }
}
