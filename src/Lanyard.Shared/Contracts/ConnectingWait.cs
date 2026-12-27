namespace Lanyard.Shared.Contracts;

/// <summary>
/// The server sends a kiosk its show as soon as the connection opens, which can be a moment before
/// the kiosk's own connection reads as connected. Anything it then asks the server for has to wait
/// that moment out, not go without. Lives in Shared (not the WPF client) so it can be unit tested.
/// </summary>
public static class ConnectingWait
{
    public static readonly TimeSpan Max = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(20);

    /// <summary>Returns once <paramref name="isConnecting"/> is false, or after <paramref name="max"/>.</summary>
    public static async Task WhileAsync(Func<bool> isConnecting, TimeSpan max)
    {
        long startedAt = Environment.TickCount64;

        while (isConnecting() && Environment.TickCount64 - startedAt < max.TotalMilliseconds)
        {
            await Task.Delay(CheckEvery);
        }
    }
}
