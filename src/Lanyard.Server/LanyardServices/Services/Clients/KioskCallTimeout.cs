using Microsoft.AspNetCore.SignalR;

namespace Lanyard.Application.Services;

public static class KioskCallTimeout
{
    /// <summary>
    /// Whether a call that waits for a kiosk's result failed because this time limit ran out. When the
    /// limit cancels it, SignalR throws a <see cref="HubException"/> ("Invocation canceled by the
    /// server"), the same type as for a kiosk with no handler, so only the token tells a frozen kiosk
    /// from one that's too old.
    /// </summary>
    public static bool EndedKioskCall(this CancellationTokenSource timeout, Exception ex) =>
        ex is OperationCanceledException || (ex is HubException && timeout.IsCancellationRequested);
}
