using System.Diagnostics;

namespace Lanyard.Tests.VirtualKiosk;

// Keeps every processor busy ahead of ordinary programs, as a PC with too much to do. The kiosk
// app's own work hardly runs meanwhile. What Windows runs first (sound, and what asked to be
// treated as sound) still does.
internal static class BusyPc
{
    public static async Task ForAsync(TimeSpan time)
    {
        using Process thisProgram = Process.GetCurrentProcess();
        ProcessPriorityClass before = thisProgram.PriorityClass;
        thisProgram.PriorityClass = ProcessPriorityClass.High;

        try
        {
            long started = Stopwatch.GetTimestamp();

            Thread[] threads = [.. Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
            {
                while (Stopwatch.GetElapsedTime(started) < time)
                {
                    Thread.SpinWait(1000);
                }
            }) { IsBackground = true })];

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            await Task.Run(() => Array.ForEach(threads, x => x.Join()));
        }
        finally
        {
            thisProgram.PriorityClass = before;
        }
    }
}
