using Lanyard.Application.Services;
using Lanyard.Application.Services.Common;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

// Signing in on a kiosk by scanning the QR code on its screen with a phone.
[TestClass]
public class KioskQrSignInTests
{
    private static async Task<(KioskSignInFixture, KioskPage)> SetUpAsync(bool hasInput = true)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await f.AllowQrAsync(hasInput);

        return (f, f.Page());
    }

    private const string Expired = "This code has expired.";

    [TestMethod]
    public async Task Code_NamesTheKiosk_ThenSignsInOnce()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        string code = await f.QrCodeAsync(page);

        // Opening the page on the phone does nothing by itself.
        Assert.AreEqual(new KioskQrPlace("Arena PC", f.Location.Name), (await f.SignIn.GetQrPlaceAsync(code, null)).Data);
        Assert.IsNull(f.Sessions.Current(page));

        Assert.AreEqual("Arena PC", (await f.SignIn.SignInWithQrAsync(code, null, f.Amy.Id)).Data?.KioskName);
        Assert.AreEqual(f.Amy.Id, f.Sessions.Current(page)?.UserId);
        Assert.AreEqual(KioskSignInMethod.Qr, (await f.RecordsAsync()).Single().Method);

        Assert.IsNull((await f.SignIn.GetQrPlaceAsync(code, null)).Data);
        Assert.AreEqual(Expired, (await f.SignIn.SignInWithQrAsync(code, null, f.Ben.Id)).Error);
        Assert.AreEqual(f.Amy.Id, f.Sessions.Current(page)?.UserId);
    }

    [TestMethod]
    public async Task Code_LastsAMinute()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        string code = await f.QrCodeAsync(page);

        f.Wait(page, RotatingCodes<KioskPage>.Lifetime - TimeSpan.FromSeconds(1));
        Assert.IsNotNull((await f.SignIn.GetQrPlaceAsync(code, null)).Data);

        f.Wait(page, TimeSpan.FromSeconds(1));
        Assert.AreEqual(Expired, (await f.SignIn.SignInWithQrAsync(code, null, f.Amy.Id)).Error);
    }

    [TestMethod]
    public async Task Code_KeptWhileAPhoneSignsIn_OnlyWorksForThatPhone()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        string code = await f.QrCodeAsync(page);
        string? key = f.SignIn.HoldQrCode(code);

        Assert.IsNotNull(key);
        Assert.IsNull(f.SignIn.HoldQrCode(code), "Kept twice.");
        f.Wait(page, TimeSpan.FromMinutes(9));

        Assert.AreEqual(Expired, (await f.SignIn.SignInWithQrAsync(code, null, f.Ben.Id)).Error);
        Assert.IsTrue((await f.SignIn.SignInWithQrAsync(code, key, f.Amy.Id)).IsSuccess);
    }

    // Otherwise a passer-by's phone could leave the only way in to a screen showing a dead code.
    [TestMethod]
    public async Task Code_TakenByOnePhone_IsReplacedOnTheScreen()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        List<KioskPage> spent = [];
        f.QrCodes.OnSpent += spent.Add;

        string kept = await f.QrCodeAsync(page);
        string key = f.SignIn.HoldQrCode(kept)!;
        CollectionAssert.AreEqual(new[] { page }, spent);

        await f.SignIn.SignInWithQrAsync(await f.QrCodeAsync(page), null, f.Ben.Id);
        Assert.HasCount(2, spent);

        await f.SignIn.SignInWithQrAsync(kept, key, f.Amy.Id);
        Assert.HasCount(2, spent, "It had already gone from the screen.");
    }

    [TestMethod]
    public async Task Refused_LeavesThemSignedInWhereTheyWere()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        KioskPage other = f.Page(1);
        KioskSession there = await f.SignInAsync(other, f.Amy);
        string code = await f.QrCodeAsync(page);
        f.Wait(other, KioskSessionService.ConnectionGrace + TimeSpan.FromSeconds(5));

        Result<KioskPhoneSignIn> result = await f.SignIn.SignInWithQrAsync(code, null, f.Amy.Id);

        Assert.AreEqual("The kiosk has lost its connection. Try again when it's back.", result.Error);
        Assert.AreEqual(there.SignInId, f.Sessions.Current(other)?.SignInId);
        Assert.HasCount(1, await f.RecordsAsync());
    }

    [TestMethod]
    public async Task Phone_IsToldWhenAnAdminChangesTheTime()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync(hasInput: false);
        await f.SignIn.SignInWithQrAsync(await f.QrCodeAsync(page), null, f.Amy.Id);
        int told = 0;
        f.Sessions.OnChanged += _ => told++;

        await f.ChangeAsync(ctx => { ctx.Clients.Single().SignInIdleMinutes = 10; return Task.CompletedTask; });
        await f.Sessions.SettingsChangedAsync(f.KioskId);

        Assert.AreEqual(1, told);
        Assert.AreEqual(f.Clock.UtcNow.AddMinutes(10), (await f.SignIn.GetPhoneSignInAsync(f.Amy.Id)).Data?.IdleEndsAtUtc);
    }

    [TestMethod]
    public async Task ClockInCodesAndKioskCodes_DontWorkForEachOther()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        string kiosk = await f.QrCodeAsync(page);
        string tablet = f.Tokens.IssueQrNonce(f.Terminal.Id);

        Assert.IsNull(f.Tokens.PeekQrNonce(kiosk));
        Assert.IsFalse((await f.TimeEntries.ClockByQrAsync(kiosk, f.Amy.Id)).IsSuccess);
        Assert.IsNull((await f.SignIn.GetQrPlaceAsync(tablet, null)).Data);
        Assert.AreEqual(Expired, (await f.SignIn.SignInWithQrAsync(tablet, null, f.Amy.Id)).Error);
    }

    [TestMethod]
    [DataRow("closed")]
    [DataRow("connection lost")]
    [DataRow("QR turned off")]
    [DataRow("sign-in turned off")]
    public async Task Code_ForAScreenThatCantShowIt_DoesntSignIn(string what)
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        string code = await f.QrCodeAsync(page);

        switch (what)
        {
            case "closed": await f.Sessions.ClosePageAsync(page); break;
            case "connection lost": f.Clock.Advance(KioskSessionService.ConnectionGrace + TimeSpan.FromSeconds(1)); break;
            case "QR turned off": await f.ChangeAsync(ctx => { ctx.Clients.Single().SignInWithQr = false; return Task.CompletedTask; }); break;
            default: await f.ChangeAsync(ctx => { ctx.Clients.Single().SignInEnabled = false; return Task.CompletedTask; }); break;
        }

        if (what.EndsWith("turned off"))
        {
            Assert.IsFalse((await f.SignIn.GetQrPlaceAsync(code, null)).IsSuccess, "The phone shouldn't ask first.");
        }

        Assert.IsFalse((await f.SignIn.SignInWithQrAsync(code, null, f.Amy.Id)).IsSuccess);
        Assert.IsNull((await f.SignIn.GetPhoneSignInAsync(f.Amy.Id)).Data);
    }

    // Anybody holding the kiosk's address can open its page, but must not get a code to send to staff.
    [TestMethod]
    public async Task NoCode_WithoutTheKiosksToken_OrWithQrOff()
    {
        (KioskSignInFixture f, _) = await SetUpAsync();
        Assert.IsFalse((await f.SignIn.IssueQrCodeAsync(f.Sessions.OpenPage(f.KioskId, 0, "copied"))).IsSuccess);

        await f.ChangeAsync(ctx => { ctx.Clients.Single().SignInWithQr = false; return Task.CompletedTask; });
        Assert.AreEqual("This screen doesn't take QR codes.", (await f.SignIn.IssueQrCodeAsync(f.Page())).Error);
    }

    [TestMethod]
    public async Task Phone_KeepsThemSignedIn_WhereThereIsNothingToPress()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync(hasInput: false);
        KioskPhoneSignIn signedIn = (await f.SignIn.SignInWithQrAsync(await f.QrCodeAsync(page), null, f.Amy.Id)).Data!;
        Assert.IsFalse(signedIn.HasInput);

        int told = 0;
        f.Sessions.OnChanged += _ => told++;
        f.Wait(page, TimeSpan.FromSeconds(100));

        Assert.IsNull(f.Sessions.KeepPersonSignedIn(f.Ben.Id, signedIn.SignInId));
        Assert.IsNull(f.Sessions.KeepPersonSignedIn(f.Amy.Id, Guid.NewGuid()));
        Assert.AreEqual(0, told);
        Assert.IsNotNull(f.Sessions.KeepPersonSignedIn(f.Amy.Id, signedIn.SignInId));
        Assert.AreEqual(1, told, "The kiosk's page has to hear about it.");

        f.Wait(page, TimeSpan.FromSeconds(100));
        Assert.IsNotNull(f.Sessions.Current(page));
        f.Wait(page, TimeSpan.FromSeconds(20));
        Assert.IsNull(f.Sessions.KeepPersonSignedIn(f.Amy.Id, signedIn.SignInId), "Too late.");
        Assert.IsNull(f.Sessions.Current(page));
    }

    [TestMethod]
    public async Task Phone_SignsOut_ButAnOldPageCantEndANewerSignIn()
    {
        (KioskSignInFixture f, KioskPage page) = await SetUpAsync();
        Guid old = (await f.SignIn.SignInWithQrAsync(await f.QrCodeAsync(page), null, f.Amy.Id)).Data!.SignInId;
        Guid now = (await f.SignIn.SignInWithQrAsync(await f.QrCodeAsync(page), null, f.Amy.Id)).Data!.SignInId;

        await f.Sessions.SignOutPersonAsync(f.Amy.Id, old);
        await f.Sessions.SignOutPersonAsync(f.Ben.Id, now);
        Assert.AreEqual(now, f.Sessions.Current(page)?.SignInId);

        await f.Sessions.SignOutPersonAsync(f.Amy.Id, now);
        Assert.IsNull(f.Sessions.Current(page));
        Assert.AreEqual(KioskSignInEndReason.SignedOut, (await f.EndedRecordAsync(now)).EndReason);
    }
}
