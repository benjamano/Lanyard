using Lanyard.Shared.Enum;

namespace Lanyard.Shared.Kiosk;

/// <summary>
/// One word the kiosk app leaves on its disk about how it closed, so its next run can say why it
/// restarted. Failing to read or write it is never allowed to matter to the kiosk.
/// </summary>
public sealed class KioskExitNote(string path)
{
    private const string Running = "Running";

    private readonly Lock _lock = new();
    private bool _left;

    /// <summary>
    /// Reads the last run's note and marks this one as running. Null when there is no note to go
    /// on: the first run ever, or the first since the kiosk learned to leave one.
    /// </summary>
    public KioskLastExit? Begin()
    {
        try
        {
            string? last = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            Write(Running);

            return last is null ? null
                : last == Running ? KioskLastExit.Unexpected
                : System.Enum.TryParse(last, out KioskLastExit exit) && System.Enum.IsDefined(exit) ? exit
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>The first reason given wins: closing for an update also looks like an ordinary close.</summary>
    public void Leave(KioskLastExit exit)
    {
        lock (_lock)
        {
            if (!_left)
            {
                _left = true;
                TryWrite(exit.ToString());
            }
        }
    }

    /// <summary>A crash is a crash, whatever the app was about to do.</summary>
    public void Crashed()
    {
        lock (_lock)
        {
            _left = true;
            TryWrite(nameof(KioskLastExit.Unexpected));
        }
    }

    /// <summary>What <see cref="Leave"/> was called for didn't happen, so the reason no longer counts.</summary>
    public void StayedOpen()
    {
        lock (_lock)
        {
            _left = false;
            TryWrite(Running);
        }
    }

    private void TryWrite(string word)
    {
        try
        {
            Write(word);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The next run says it doesn't know, or that this one stopped unexpectedly.
        }
    }

    private void Write(string word)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
        }

        File.WriteAllText(path, word);
    }
}
