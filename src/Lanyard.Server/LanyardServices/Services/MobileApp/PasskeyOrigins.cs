using System.Buffers.Text;

namespace Lanyard.Application.Services.MobileApp;

// Where a passkey may be made or used from (IdentityPasskeyOptions.ValidateOrigin, Program.cs).
//
// In a browser, and in the iPhone app, the passkey carries the site's own origin
// (https://lanyard...), which must match the page that asked - Identity's default rule, kept here.
// Android's app is different: its WebView hands passkeys to the phone's Credential Manager as the
// app, so the passkey's origin is "android:apk-key-hash:" plus the app's signing key. Those are
// accepted only for the keys the site already vouches for in /.well-known/assetlinks.json
// (MobileApp__AndroidCertFingerprints), so a different app can't use Lanyard passkeys.
public static class PasskeyOrigins
{
    public const string AndroidPrefix = "android:apk-key-hash:";

    // A key's SHA-256 as written in assetlinks.json (AA:BB:...) to the origin Android reports for an
    // app signed with it: the 32 raw bytes, base64url without padding. Null if it isn't a SHA-256.
    public static string? AndroidOrigin(string fingerprint)
    {
        string hex = fingerprint.Replace(":", "").Trim();
        if (hex.Length != 64)
        {
            return null;
        }

        try
        {
            return AndroidPrefix + Base64Url.EncodeToString(Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // origin and crossOrigin come from the passkey (clientDataJSON); requestOrigin is the Origin
    // header of the request carrying it (null unless there's exactly one).
    public static bool IsValid(string? origin, bool crossOrigin, string? requestOrigin, MobileAppOptions app)
    {
        if (string.IsNullOrEmpty(origin) || crossOrigin)
        {
            return false;
        }

        if (origin.StartsWith(AndroidPrefix, StringComparison.Ordinal))
        {
            return app.AndroidCertFingerprints.Any(fingerprint => string.Equals(AndroidOrigin(fingerprint), origin, StringComparison.Ordinal));
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri)
            && Uri.TryCreate(requestOrigin, UriKind.Absolute, out Uri? requestUri)
            && originUri == requestUri;
    }
}
