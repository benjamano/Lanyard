using Lanyard.Application.Services.MobileApp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.MobileApp;

// Passkeys from a browser must match the page that asked (Identity's default); passkeys made in the
// Android app carry the app's signing key instead, and only the keys in assetlinks.json are trusted.
[TestClass]
public class PasskeyOriginsTests
{
    private const string Site = "https://lanyard.example.co.uk";

    // One of the real app's signing keys (from production's assetlinks.json), and the origin Android reports for it
    // (worked out with Android's own recipe: base64url of the raw SHA-256, no padding).
    private const string PlayKey = "3C:5E:6B:78:C3:09:C5:4E:87:85:67:75:F3:23:BB:F2:AC:4E:F4:60:9B:31:87:53:AB:D2:BE:64:39:D4:3B:1C";
    private const string PlayOrigin = "android:apk-key-hash:PF5reMMJxU6HhWd18yO78qxO9GCbMYdTq9K-ZDnUOxw";

    private static MobileAppOptions App(params string[] keys) => new() { AndroidCertFingerprints = [.. keys] };

    [TestMethod]
    public void AndroidOrigin_MatchesAndroidsEncoding()
    {
        Assert.AreEqual(PlayOrigin, PasskeyOrigins.AndroidOrigin(PlayKey));
        Assert.AreEqual(PlayOrigin, PasskeyOrigins.AndroidOrigin(PlayKey.ToLowerInvariant()));
    }

    [TestMethod]
    public void AndroidOrigin_NotASha256_IsNull()
    {
        Assert.IsNull(PasskeyOrigins.AndroidOrigin("AB:CD"));
        Assert.IsNull(PasskeyOrigins.AndroidOrigin(new string('Z', 64)));
    }

    [TestMethod]
    public void Browser_SameOrigin_IsValid()
    {
        Assert.IsTrue(PasskeyOrigins.IsValid(Site, false, Site, App()));
    }

    [TestMethod]
    public void Browser_DifferentOriginOrNoHeader_IsRefused()
    {
        Assert.IsFalse(PasskeyOrigins.IsValid("https://evil.example", false, Site, App()));
        Assert.IsFalse(PasskeyOrigins.IsValid(Site, false, null, App()));
        Assert.IsFalse(PasskeyOrigins.IsValid(Site, true, Site, App()));
        Assert.IsFalse(PasskeyOrigins.IsValid(null, false, Site, App()));
    }

    [TestMethod]
    public void AndroidApp_TrustedKey_IsValid()
    {
        Assert.IsTrue(PasskeyOrigins.IsValid(PlayOrigin, false, Site, App("AA:BB", PlayKey)));
    }

    [TestMethod]
    public void AndroidApp_UnknownKeyOrNoneConfigured_IsRefused()
    {
        Assert.IsFalse(PasskeyOrigins.IsValid(PlayOrigin, false, Site, App()));
        Assert.IsFalse(PasskeyOrigins.IsValid("android:apk-key-hash:somethingElse", false, Site, App(PlayKey)));
    }
}
