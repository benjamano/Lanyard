using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Notifications;

public enum NativePushPlatform
{
    // Android, through Firebase Cloud Messaging.
    Fcm,

    // iPhone, through Apple Push Notification service.
    Apns
}

// The iPhone and Android apps' push tokens are kept with the browsers' subscriptions
// (UserPushSubscription), so the device list, the test button, sign-out removal and stale-device
// cleanup treat them all alike. Their Endpoint is the platform and token, "fcm:<token>" or
// "apns:<token>", and P256dh/Auth (Web Push encryption keys, which native pushes don't use) hold
// NativeKeyPlaceholder. lanyardPush.js builds these inside the app.
public static class NativePushEndpoint
{
    public const string FcmPrefix = "fcm:";
    public const string ApnsPrefix = "apns:";
    public const string NativeKeyPlaceholder = "native";

    // Tokens are opaque; these bounds only keep junk out. FCM tokens are ~160 characters of
    // base64url plus ':'; APNs tokens are 64+ hex characters.
    private const int MinTokenLength = 32;
    private const int MaxTokenLength = 512;

    public static bool IsNative(string? endpoint) => TryParse(endpoint, out _, out _);

    public static bool TryParse(string? endpoint, out NativePushPlatform platform, out string token)
    {
        platform = default;
        token = string.Empty;

        if (string.IsNullOrEmpty(endpoint))
        {
            return false;
        }

        if (endpoint.StartsWith(FcmPrefix, StringComparison.Ordinal))
        {
            platform = NativePushPlatform.Fcm;
            token = endpoint[FcmPrefix.Length..];
            return IsValidToken(token, c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':');
        }

        if (endpoint.StartsWith(ApnsPrefix, StringComparison.Ordinal))
        {
            platform = NativePushPlatform.Apns;
            token = endpoint[ApnsPrefix.Length..];
            return IsValidToken(token, char.IsAsciiHexDigit);
        }

        return false;
    }

    private static bool IsValidToken(string token, Func<char, bool> allowed) =>
        token.Length is >= MinTokenLength and <= MaxTokenLength && token.All(allowed);
}

public enum NativePushResult
{
    Delivered,

    // The app was removed or the token replaced: forget the device.
    Gone,

    // Our request was refused (keys, project or payload): keep the device, log an error.
    Rejected,

    // Network trouble or the service busy: counts towards MaxConsecutiveFailures.
    Failed
}

public interface INativePushClient
{
    // Whether the keys for that platform are set (NativePushOptions). Devices on a platform that
    // isn't configured are left alone, not counted as failures.
    bool IsConfigured(NativePushPlatform platform);

    bool IsAnyConfigured { get; }

    // Never throws for a send that fails; returns how it went.
    Task<NativePushResult> SendAsync(NativePushPlatform platform, string token, PushContent content, CancellationToken cancellationToken = default);
}

// Push:Native settings (Railway variables, never committed):
//   Push__Native__FcmServiceAccountJson   the Firebase service account JSON (Firebase console > Project
//                                         settings > Service accounts > Generate new private key)
//   Push__Native__ApnsKeyId               the APNs key's Key ID (developer.apple.com > Keys)
//   Push__Native__ApnsTeamId              the Apple team ID
//   Push__Native__ApnsPrivateKey          the contents of the AuthKey_XXXX.p8 file
//   Push__Native__ApnsBundleId            defaults to the app's id
//   Push__Native__ApnsUseSandbox          true only for builds run straight from Xcode; TestFlight and
//                                         the App Store use the production service
public class NativePushOptions
{
    public const string SectionName = "Push:Native";

    public string? FcmServiceAccountJson { get; set; }

    public string? ApnsKeyId { get; set; }
    public string? ApnsTeamId { get; set; }
    public string? ApnsPrivateKey { get; set; }
    public string ApnsBundleId { get; set; } = "uk.co.benjaminmercer.lanyard";
    public bool ApnsUseSandbox { get; set; }

    // Settings that couldn't be read, and what is used instead. Logged when the sender is first needed.
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    // Every signed-in page needs the sender, so one that throws over a typo breaks them all.
    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        FcmServiceAccountJson = section[nameof(FcmServiceAccountJson)];
        ApnsKeyId = section[nameof(ApnsKeyId)];
        ApnsTeamId = section[nameof(ApnsTeamId)];
        ApnsPrivateKey = section[nameof(ApnsPrivateKey)];
        ApnsBundleId = section[nameof(ApnsBundleId)] ?? ApnsBundleId;
        ApnsUseSandbox = settings.YesNo(nameof(ApnsUseSandbox), ApnsUseSandbox);
        Mistyped = settings.Mistyped;
    }
}
