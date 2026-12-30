using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

/// <summary>
/// Asks Windows to treat the calling thread as one that plays sound (its Multimedia Class Scheduler
/// Service), so a busy PC still runs it on time.
/// </summary>
public static class AudioThreadPriority
{
    // What the thread was given, so the same thread can give it back.
    [ThreadStatic]
    private static IntPtr _granted;

    // So a refusal isn't asked about again for every piece of audio.
    [ThreadStatic]
    private static bool _asked;

    private static int _warned;

    public static void Raise(ILogger logger)
    {
        if (_asked)
        {
            return;
        }

        _asked = true;
        uint taskIndex = 0;
        _granted = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);

        // Without it the thread still has the highest ordinary priority.
        if (_granted == IntPtr.Zero && Interlocked.Exchange(ref _warned, 1) == 0)
        {
            logger.LogWarning("MusicPlayer: Windows wouldn't give the music's thread its audio priority (error {Error})", Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Puts the thread back as it was, before it goes on to other work.</summary>
    public static void Restore()
    {
        _asked = false;

        if (_granted != IntPtr.Zero)
        {
            AvRevertMmThreadCharacteristics(_granted);
            _granted = IntPtr.Zero;
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
