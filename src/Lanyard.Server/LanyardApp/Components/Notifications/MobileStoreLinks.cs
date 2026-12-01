using Lanyard.Application.Services.MobileApp;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.Components.Notifications;

// The store page for this phone's Lanyard app, once that app is published (MobileAppOptions). Where
// there is one, the install popup, Account Management and Get Started send iPhones and Android phones
// there instead of walking them through Add to Home Screen.
public static class MobileStoreLinks
{
    public const string AppName = "Lanyard";

    public static string? For(DeviceDescription? device, MobileAppOptions options) => device switch
    {
        // iPhone only: the app is built for iPhone, and an iPad gets the full-size site from its
        // Home Screen instead.
        { Platform: DevicePlatform.IPhone } when !string.IsNullOrWhiteSpace(options.AppStoreUrl) => options.AppStoreUrl,
        { Platform: DevicePlatform.Android } when !string.IsNullOrWhiteSpace(options.PlayStoreUrl) => options.PlayStoreUrl,
        _ => null
    };

    public static string ButtonLabel(DeviceDescription device) =>
        device.IsApple ? $"Get {AppName} from the App Store" : $"Get {AppName} on Google Play";
}
