namespace Lanyard.Application.Services.Notifications;

public record PushSendSummary(int Devices, int Delivered, int Removed);

public interface IPushSender
{
    // False when the server has no VAPID keys (production without Push__ settings): push is off
    // and only email goes out.
    bool IsConfigured { get; }

    string? PublicKey { get; }

    // Whether this device can be pushed to with the keys this server has: a browser needs the VAPID
    // keys, the iPhone or Android app needs its platform's (NativePushOptions). Pages use it to offer
    // "Turn on" only where it would actually work.
    bool IsAvailableFor(DeviceReport device);

    // Sends to every device the person has switched on, or only the one endpoint when given (the
    // "send a test" button). Never throws: failures are logged and reflected in the summary.
    Task<PushSendSummary> SendToUserAsync(string userId, PushContent content, string? onlyEndpoint = null, CancellationToken cancellationToken = default);
}
