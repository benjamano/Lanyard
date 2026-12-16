namespace Lanyard.Application.Services.MobileApp;

// The iPhone and Android apps (src/Lanyard.Mobile), for the files phones fetch from the site to trust
// them: /.well-known/assetlinks.json (Android) and /.well-known/apple-app-site-association (iPhone).
// With them, Lanyard links open in the app instead of the browser, and the app can use the site's
// saved sign-ins and passkeys. Each file is a 404 until its values are set, so nothing claims an app
// that isn't published yet.
//
//   MobileApp__AndroidCertFingerprints__0.. every SHA-256 Google Play lists under App signing, as
//                                          AA:BB:... ("Copy all certificate fingerprints"): the
//                                          classical and post-quantum keys and any previous app signing
//                                          keys, since installed copies can still identify as an older
//                                          key. They also decide which app passkeys the server accepts
//                                          (PasskeyOrigins). Add a local signing key only to test
//                                          local builds.
//   MobileApp__AppleTeamId                  the 10-character team ID from the Apple Developer account.
public class MobileAppOptions
{
    public const string SectionName = "MobileApp";

    // Must match appId in src/Lanyard.Mobile/capacitor.config.ts.
    public string AppId { get; set; } = "uk.co.benjaminmercer.lanyard";

    public List<string> AndroidCertFingerprints { get; set; } = [];

    public string? AppleTeamId { get; set; }

    // The store pages, once the apps are published. Where set, the install steps (install popup,
    // Account Management, Get Started) send that platform's phones to the store instead of
    // walking them through Add to Home Screen.
    //   MobileApp__AppStoreUrl    https://apps.apple.com/app/id<number>
    //   MobileApp__PlayStoreUrl   https://play.google.com/store/apps/details?id=uk.co.benjaminmercer.lanyard
    public string? AppStoreUrl { get; set; }
    public string? PlayStoreUrl { get; set; }
}
