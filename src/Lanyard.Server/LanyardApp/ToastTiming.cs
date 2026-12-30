namespace Lanyard.App;

/// <summary>
/// How long a toast stays up. Long enough to read: three seconds plus a second for every fifteen
/// characters, never under five seconds or over twelve. An error stays at least ten, because it
/// is the one a person needs to have read.
/// </summary>
public static class ToastTiming
{
    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShortestError = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(12);

    public static TimeSpan Lifetime(string? message, bool isError)
    {
        int length = message?.Length ?? 0;
        TimeSpan toRead = TimeSpan.FromSeconds(3 + Math.Ceiling(length / 15.0));
        TimeSpan least = isError ? ShortestError : Shortest;

        return toRead < least ? least : toRead > Longest ? Longest : toRead;
    }
}
