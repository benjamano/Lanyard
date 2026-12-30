using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Lanyard.Client.Health;

/// <summary>
/// Logs when the whole client hitches. A thread that does nothing but sleep should wake on time, so
/// when it's late the PC or .NET held the client up, and anything else in it (music, DMX) may have
/// been held up too.
/// </summary>
public sealed class ClientStallMonitor(ILogger<ClientStallMonitor> logger)
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    // About when the music's queued audio runs out (see MusicPlayer).
    private static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(200);

    // Longer than this is the PC having been asleep, not a hitch.
    private static readonly TimeSpan AsleepThreshold = TimeSpan.FromMinutes(1);

    private Thread? _thread;

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "Client stall monitor" };
        _thread.Start();
    }

    private void Run()
    {
        int count = 0;
        TimeSpan longest = TimeSpan.Zero;
        TimeSpan garbageCollection = TimeSpan.Zero;
        long? lastLogged = null;

        while (true)
        {
            TimeSpan collectedBefore = GC.GetTotalPauseDuration();
            long started = Stopwatch.GetTimestamp();

            Thread.Sleep(CheckInterval);

            TimeSpan late = Stopwatch.GetElapsedTime(started) - CheckInterval;

            if (late >= StallThreshold && late < AsleepThreshold)
            {
                count++;
                longest = late > longest ? late : longest;
                garbageCollection += GC.GetTotalPauseDuration() - collectedBefore;
            }

            if (count == 0 || (lastLogged is long last && Stopwatch.GetElapsedTime(last) < LogInterval))
            {
                continue;
            }

            logger.LogWarning(
                "Client hitched {Count} time(s), the longest for {LongestMs}ms. .NET memory clean-up accounts for {GcMs}ms in total",
                count, Math.Round(longest.TotalMilliseconds), Math.Round(garbageCollection.TotalMilliseconds));

            lastLogged = Stopwatch.GetTimestamp();
            count = 0;
            longest = TimeSpan.Zero;
            garbageCollection = TimeSpan.Zero;
        }
    }
}
