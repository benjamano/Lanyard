using Lanyard.Application.Services.MobileApp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.MobileApp;

[TestClass]
public class LanyardAppWelcomeTests
{
    private const string AndroidApp = "Mozilla/5.0 (Linux; Android 14; Pixel 8; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/124.0.0.0 Mobile Safari/537.36 LanyardApp";
    private const string IPhoneApp = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 LanyardApp LanyardEdgeToEdge";
    private const string IPhoneSafari = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";

    [TestMethod]
    public void IsLanyardApp_TrueForBothStoreApps_FalseForABrowser()
    {
        Assert.IsTrue(LanyardAppWelcome.IsLanyardApp(AndroidApp));
        Assert.IsTrue(LanyardAppWelcome.IsLanyardApp(IPhoneApp));
        Assert.IsFalse(LanyardAppWelcome.IsLanyardApp(IPhoneSafari));
        Assert.IsFalse(LanyardAppWelcome.IsLanyardApp(null));
    }

    [TestMethod]
    [DataRow("/", false, IPhoneApp, true)]
    [DataRow("", false, AndroidApp, true)]
    [DataRow("/", true, IPhoneApp, false)]
    [DataRow("/", false, IPhoneSafari, false)]
    [DataRow("/privacy", false, IPhoneApp, false)]
    [DataRow("/login", false, IPhoneApp, false)]
    public void ShouldSkipPublicHome_OnlySignedOutAppAtTheRoot(string path, bool signedIn, string userAgent, bool expected)
    {
        Assert.AreEqual(expected, LanyardAppWelcome.ShouldSkipPublicHome(path, signedIn, userAgent));
    }

    [TestMethod]
    public void AfterSignIn_BrowserGoesWhereItWasGoing()
    {
        Assert.AreEqual("/rota", LanyardAppWelcome.AfterSignIn(IPhoneSafari, alreadyWelcomed: false, "/rota"));
        Assert.AreEqual("/", LanyardAppWelcome.AfterSignIn(IPhoneSafari, alreadyWelcomed: false, null));
    }

    [TestMethod]
    public void AfterSignIn_FirstAppSignInGoesThroughWelcome()
    {
        Assert.AreEqual("/welcome", LanyardAppWelcome.AfterSignIn(AndroidApp, alreadyWelcomed: false, null));
        Assert.AreEqual("/welcome?returnUrl=%2Fchat%3Fid%3D4", LanyardAppWelcome.AfterSignIn(AndroidApp, alreadyWelcomed: false, "/chat?id=4"));
    }

    [TestMethod]
    public void AfterSignIn_AppRelativeReturnUrlSurvivesWelcome()
    {
        string welcome = LanyardAppWelcome.AfterSignIn(IPhoneApp, alreadyWelcomed: false, "~/rota");

        Assert.AreEqual("/welcome?returnUrl=%2Frota", welcome);
        Assert.AreEqual("/rota", LanyardAppWelcome.SafeReturnUrl(Uri.UnescapeDataString(welcome.Split("returnUrl=")[1])));
        Assert.AreEqual("/rota", LanyardAppWelcome.AfterSignIn(IPhoneSafari, alreadyWelcomed: false, "~/rota"));
    }

    [TestMethod]
    public void AfterSignIn_GetStartedIsReplacedByWelcome()
    {
        Assert.AreEqual("/welcome", LanyardAppWelcome.AfterSignIn(IPhoneApp, alreadyWelcomed: false, "/get-started"));
    }

    [TestMethod]
    public void AfterSignIn_WelcomedPhoneSkipsIt()
    {
        Assert.AreEqual("/rota", LanyardAppWelcome.AfterSignIn(IPhoneApp, alreadyWelcomed: true, "/rota"));
    }

    [TestMethod]
    [DataRow("/rota", "/rota")]
    [DataRow(null, "/")]
    [DataRow("", "/")]
    [DataRow("//evil.example", "/")]
    [DataRow("/\\evil.example", "/")]
    [DataRow("https://evil.example", "/")]
    [DataRow("/welcome", "/")]
    public void SafeReturnUrl_OnlyLocalPaths(string? returnUrl, string expected)
    {
        Assert.AreEqual(expected, LanyardAppWelcome.SafeReturnUrl(returnUrl));
    }
}
