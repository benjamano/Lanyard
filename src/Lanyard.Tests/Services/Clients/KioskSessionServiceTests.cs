using Lanyard.Infrastructure.DataAccess;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskSessionServiceTests
{
    // --- A copied kiosk address ---

    [TestMethod]
    public async Task CopiedAddress_OpenedElsewhere_IsNotSignedIn_AndCannotSignOutOrKeepAlive()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage kiosk = f.Page();
        await f.SignInAsync(kiosk, f.Amy);

        // The same kiosk, screen and viewer token: everything a copied address holds.
        KioskPage copy = f.Page();

        Assert.IsNull(f.Sessions.Current(copy));
        Assert.IsNull(f.Sessions.Touch(copy));
        Assert.IsNull(await f.Sessions.CheckAsync(copy));

        await f.Sessions.SignOutAsync(copy);
        await f.Sessions.ClosePageAsync(copy);
        Assert.IsNotNull(f.Sessions.Current(kiosk));

        // The copy being open and in use doesn't stand in for the kiosk's own page.
        for (int i = 0; i < 4; i++)
        {
            f.Clock.Advance(TimeSpan.FromSeconds(5));
            f.Sessions.Seen(copy);
            f.Sessions.Touch(copy);
        }

        Assert.IsNull(f.Sessions.Current(kiosk));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("made-up")]
    public async Task Start_WithoutTheKiosksToken_IsRefused(string? token)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Sessions.OpenPage(f.KioskId, 0, token);

        Result<KioskSession> result = await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Pin);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(f.Sessions.Current(page));
        Assert.IsEmpty(await f.RecordsAsync());
    }

    [TestMethod]
    public async Task Start_WithAnotherKiosksToken_IsRefused()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();

        KioskPage page = f.Sessions.OpenPage(f.KioskId, 0, f.ViewerTokens.IssueViewerToken(Guid.NewGuid()));

        Result<KioskSession> result = await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Pin);

        Assert.IsFalse(result.IsSuccess);
    }

    // --- Ending after no use ---

    [TestMethod]
    public async Task NotUsed_EndsAtTheChosenTime_AndALateTouchDoesNotBringItBack()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession session = await f.SignInAsync(page, f.Amy);
        Assert.AreEqual(f.Clock.UtcNow.AddMinutes(2), session.IdleEndsAtUtc);

        f.Wait(page, TimeSpan.FromSeconds(119));
        Assert.IsNotNull(f.Sessions.Current(page));

        f.Wait(page, TimeSpan.FromSeconds(1));
        Assert.IsNull(f.Sessions.Touch(page));
        Assert.IsNull(f.Sessions.Current(page));

        Assert.AreEqual(KioskSignInEndReason.NotUsed, (await f.EndedRecordAsync(session.SignInId)).EndReason);
    }

    [TestMethod]
    public async Task Touch_StartsTheTimeAgain_ButNeverPastTwelveHours()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession session = await f.SignInAsync(page, f.Amy);

        for (DateTime until = f.Clock.UtcNow.AddHours(12).AddMinutes(-1); f.Clock.UtcNow < until;)
        {
            f.Wait(page, TimeSpan.FromMinutes(1));
            Assert.IsNotNull(f.Sessions.Touch(page));
        }

        f.Wait(page, TimeSpan.FromMinutes(1));

        Assert.IsNull(f.Sessions.Touch(page));
        Assert.AreEqual(KioskSignInEndReason.TimeLimit, (await f.EndedRecordAsync(session.SignInId)).EndReason);
    }

    [TestMethod]
    public async Task WithNothingToPress_TouchDoesNotExtendIt()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await f.ChangeAsync(async ctx =>
        {
            (await ctx.Clients.SingleAsync()).SignInWithQr = true;
            (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 0)).HasInput = false;
        });
        KioskPage page = f.Page();
        Assert.IsFalse((await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Pin)).IsSuccess);
        Assert.IsTrue((await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Qr)).IsSuccess);

        f.Wait(page, TimeSpan.FromSeconds(100));
        f.Sessions.Touch(page);
        f.Wait(page, TimeSpan.FromSeconds(20));

        Assert.IsNull(f.Sessions.Current(page));
    }

    [TestMethod]
    public async Task Sweep_EndsAnUnusedSignIn_AndTellsThePage()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession session = await f.SignInAsync(page, f.Amy);
        List<KioskScreenKey> changed = [];
        f.Sessions.OnChanged += _ => throw new InvalidOperationException("another page's handler");
        f.Sessions.OnChanged += changed.Add;

        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Sessions.SweepAsync(recheck: false);

        CollectionAssert.AreEqual(new[] { page.Screen }, changed);
        Assert.IsNotNull((await f.RecordsAsync()).Single(x => x.Id == session.SignInId).EndedAtUtc);
    }

    // --- Losing the connection ---

    [TestMethod]
    public async Task ConnectionLost_EndsAfterFifteenSeconds_AndComingBackDoesNotRestoreIt()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession session = await f.SignInAsync(page, f.Amy);

        f.Clock.Advance(TimeSpan.FromSeconds(15));
        f.Sessions.Seen(page);
        Assert.IsNotNull(f.Sessions.Current(page));

        f.Clock.Advance(TimeSpan.FromSeconds(16));
        f.Sessions.Seen(page);

        Assert.IsNull(f.Sessions.Current(page));
        Assert.AreEqual(KioskSignInEndReason.ConnectionLost, (await f.EndedRecordAsync(session.SignInId)).EndReason);
    }

    [TestMethod]
    public async Task PageClosed_SignsOut_AndTheNextPageStartsSignedOut()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);

        await f.Sessions.ClosePageAsync(page);

        Assert.IsNull(f.Sessions.Current(page));
        Assert.IsNull(f.Sessions.Current(f.Page()));
        Assert.IsFalse((await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Pin)).IsSuccess);
        Assert.IsNull(f.Sessions.Current(page));
    }

    // --- A restart ---

    [TestMethod]
    public async Task ServerRestart_NobodyIsSignedIn_AndTheOpenRecordIsClosed()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);
        f.Clock.Advance(TimeSpan.FromSeconds(10));

        KioskSessionService restarted = f.Restarted();

        Assert.IsNull(restarted.Current(page));
        Assert.IsNull(restarted.Current(restarted.OpenPage(f.KioskId, 0, f.Token)));

        // Somebody signing in before the old records are closed isn't caught up in it.
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        KioskPage after = restarted.OpenPage(f.KioskId, 1, f.Token);
        Result<KioskSession> ben = await restarted.StartAsync(after, f.Ben.Id, KioskSignInMethod.Pin);
        Assert.IsTrue(ben.IsSuccess, ben.Error);
        await restarted.CloseLeftOpenAsync();

        List<KioskSignIn> records = await f.RecordsAsync();
        Assert.AreEqual(KioskSignInEndReason.ServerRestarted, records.Single(x => x.UserId == f.Amy.Id).EndReason);
        Assert.IsNull(records.Single(x => x.UserId == f.Ben.Id).EndedAtUtc);
        Assert.IsNotNull(restarted.Current(after));
    }

    [TestMethod]
    public async Task RecordLeftByAnotherServer_IsClosedLater_ButNotOneStillSignedIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);

        // Written by the server being replaced, just after this one started.
        await f.ChangeAsync(ctx =>
        {
            ctx.KioskSignIns.Add(new KioskSignIn { Id = Guid.NewGuid(), CompanyId = f.Company.Id, ClientId = f.KioskId, DisplayIndex = 1, UserId = f.Ben.Id, StartedAtUtc = f.Clock.UtcNow });
            return Task.CompletedTask;
        });

        f.Wait(page, TimeSpan.FromSeconds(90));
        await f.Sessions.CloseLeftOpenAsync();

        List<KioskSignIn> records = await f.RecordsAsync();
        Assert.IsNull(records.Single(x => x.UserId == f.Amy.Id).EndedAtUtc);
        Assert.AreEqual(KioskSignInEndReason.ServerRestarted, records.Single(x => x.UserId == f.Ben.Id).EndReason);
    }

    [TestMethod]
    public async Task KioskLeftOnItsSignInScreenForDays_StillTakesASignIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        for (int hour = 0; hour < 60; hour++)
        {
            f.Clock.Advance(TimeSpan.FromHours(1));
            f.Sessions.Seen(page);
        }

        Result<KioskSession> result = await f.Sessions.StartAsync(page, f.Amy.Id, KioskSignInMethod.Pin);
        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    // --- Somebody else, another kiosk, clocking out ---

    [TestMethod]
    public async Task SomebodyElse_TakesOverTheScreen()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        await f.SignInAsync(page, f.Amy);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        await f.SignInAsync(page, f.Ben);

        Assert.AreEqual("Ben T.", f.Sessions.Current(page)?.DisplayName);

        List<KioskSignIn> records = await f.RecordsAsync();
        Assert.AreEqual(KioskSignInEndReason.SomebodyElseSignedIn, records[0].EndReason);
        Assert.IsNull(records[1].EndedAtUtc);
    }

    [TestMethod]
    public async Task SamePerson_OnAnotherScreen_IsSignedOutOfTheFirst()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage first = f.Page(0);
        KioskPage second = f.Page(1);
        KioskSession session = await f.SignInAsync(first, f.Amy);
        await f.SignInAsync(second, f.Amy);

        Assert.IsNull(f.Sessions.Current(first));
        Assert.IsNotNull(f.Sessions.Current(second));
        Assert.AreEqual(KioskSignInEndReason.SignedInOnAnotherKiosk, (await f.EndedRecordAsync(session.SignInId)).EndReason);
    }

    [TestMethod]
    public async Task ClockingOut_SignsThemOut_ButNobodyElse()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage amys = f.Page(0);
        KioskPage bens = f.Page(1);
        KioskSession session = await f.SignInAsync(amys, f.Amy);
        await f.SignInAsync(bens, f.Ben);

        Result<ClockActionResult> clocked = await f.TimeEntries.ClockByPinAsync(f.Terminal.Id, f.Amy.Id, KioskSignInFixture.AmyPin);

        Assert.AreEqual(ClockDirection.Out, clocked.Data?.Direction, clocked.Error);
        Assert.IsNull(f.Sessions.Current(amys));
        Assert.IsNotNull(f.Sessions.Current(bens));
        Assert.AreEqual(KioskSignInEndReason.ClockedOut, (await f.EndedRecordAsync(session.SignInId)).EndReason);
    }

    // --- No longer allowed ---

    [TestMethod]
    [DataRow("locked", KioskSignInEndReason.AccountChanged)]
    [DataRow("left the location", KioskSignInEndReason.AccountChanged)]
    [DataRow("password changed", KioskSignInEndReason.AccountChanged)]
    [DataRow("PIN changed", KioskSignInEndReason.AccountChanged)]
    [DataRow("sign-in off", KioskSignInEndReason.KioskChanged)]
    [DataRow("screen off", KioskSignInEndReason.KioskChanged)]
    [DataRow("PIN off", KioskSignInEndReason.KioskChanged)]
    [DataRow("kiosk moved", KioskSignInEndReason.KioskChanged)]
    [DataRow("no location", KioskSignInEndReason.KioskChanged)]
    [DataRow("unpaired", KioskSignInEndReason.KioskChanged)]
    [DataRow("company switched off", KioskSignInEndReason.KioskChanged)]
    public async Task AnythingThatStopsThemSigningIn_EndsIt(string what, KioskSignInEndReason expected)
    {
        foreach (bool sweep in new[] { true, false })
        {
            KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
            await f.ChangeAsync(async ctx => ctx.ClientCredentials.Add(new ClientCredential { Id = Guid.NewGuid(), ClientId = f.KioskId, SecretHash = "x" }));
            KioskPage page = f.Page();
            KioskSession session = await f.SignInAsync(page, f.Amy);
            await f.Sessions.SweepAsync(recheck: true);
            Assert.IsNotNull(await f.Sessions.CheckAsync(page), "Ended with nothing changed.");

            await f.ChangeAsync(async ctx =>
            {
                Client kiosk = await ctx.Clients.SingleAsync();
                UserProfile amy = await ctx.Users.SingleAsync(x => x.Id == f.Amy.Id);

                switch (what)
                {
                    case "locked": amy.LockoutEnd = new DateTimeOffset(f.Clock.UtcNow.AddYears(1), TimeSpan.Zero); break;
                    case "left the location": ctx.UserLocationMemberships.Remove(await ctx.UserLocationMemberships.SingleAsync(x => x.UserId == amy.Id)); break;
                    case "password changed": amy.SecurityStamp = "changed"; break;
                    case "PIN changed": (await ctx.UserClockInPins.SingleAsync(x => x.UserId == amy.Id)).SetDate = f.Clock.UtcNow; break;
                    case "sign-in off": kiosk.SignInEnabled = false; break;
                    case "screen off": (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 0)).SignInMode = KioskSignInMode.Off; break;
                    case "PIN off": kiosk.SignInWithPin = false; break;
                    case "no location": kiosk.LocationId = null; break;
                    case "unpaired": (await ctx.ClientCredentials.SingleAsync()).IsActive = false; break;
                    case "company switched off": (await ctx.Companies.SingleAsync(x => x.Id == f.Company.Id)).IsActive = false; break;
                    case "kiosk moved":
                        Location other = new() { CompanyId = f.Company.Id, Name = "Norwich", IsActive = true };
                        ctx.Locations.Add(other);
                        await ctx.SaveChangesAsync();
                        ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = amy.Id, LocationId = other.Id });
                        kiosk.LocationId = other.Id;
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
                }
            });

            if (sweep)
            {
                await f.Sessions.SweepAsync(recheck: true);
            }
            else
            {
                Assert.IsNull(await f.Sessions.CheckAsync(page));
            }

            Assert.IsNull(f.Sessions.Current(page));
            Assert.AreEqual(expected, (await f.EndedRecordAsync(session.SignInId)).EndReason);
        }
    }

    [TestMethod]
    public async Task SettingsSaved_AppliesToWhoeverIsSignedInStraightAway()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage kept = f.Page(0);
        KioskPage ended = f.Page(1);
        await f.SignInAsync(kept, f.Amy);
        await f.SignInAsync(ended, f.Ben);
        List<Guid> told = [];
        f.Sessions.OnSettingsChanged += told.Add;

        await f.ChangeAsync(async ctx =>
        {
            (await ctx.Clients.SingleAsync()).SignInIdleMinutes = 5;
            (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 1)).SignInMode = KioskSignInMode.Off;
        });
        await f.Sessions.SettingsChangedAsync(f.KioskId);

        Assert.AreEqual(f.Clock.UtcNow.AddMinutes(5), f.Sessions.Current(kept)?.IdleEndsAtUtc);
        Assert.IsNull(f.Sessions.Current(ended));
        CollectionAssert.AreEqual(new[] { f.KioskId }, told);
    }

    [TestMethod]
    public async Task Start_SomebodyFromAnotherLocation_IsRefused()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await f.ChangeAsync(async ctx => ctx.UserLocationMemberships.Remove(await ctx.UserLocationMemberships.SingleAsync(x => x.UserId == f.Amy.Id)));

        Result<KioskSession> result = await f.Sessions.StartAsync(f.Page(), f.Amy.Id, KioskSignInMethod.Pin);

        Assert.AreEqual("You don't work at this location.", result.Error);
    }

    [TestMethod]
    public async Task GetScreen_IsNull_UnlessBothTheKioskAndTheScreenAskForSignIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await f.ChangeAsync(async ctx => (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 1)).SignInMode = KioskSignInMode.Off);

        Assert.AreEqual(KioskSignInMode.HideEverything, (await f.Sessions.GetScreenAsync(f.KioskId, 0)).Data?.Mode);
        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 1)).Data);

        await f.ChangeAsync(async ctx => (await ctx.Clients.SingleAsync()).SignInEnabled = false);
        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 0)).Data);
    }

    // Somebody who copied the kiosk's address can change any part of it.
    [TestMethod]
    public async Task GetScreen_ForAShowStaffSignInToSee_HidesItWhereverElseItIsAskedFor()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        Guid show;

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            List<ClientProjectionSettings> rows = await ctx.ClientProjectionSettings.OrderBy(x => x.DisplayIndex).ToListAsync();
            show = rows[0].ProjectionProgramId;
            rows[1].SignInMode = KioskSignInMode.Off;
            await ctx.SaveChangesAsync();
        }

        async Task<string?> ProblemAsync(Guid kiosk, int display, bool temporary = false, Guid? of = null) =>
            (await f.Sessions.GetScreenAsync(kiosk, display, of ?? show, temporary)).Data?.Problem;
        const string Hidden = "This show isn't set up on this screen.";

        Assert.AreEqual(Hidden, await ProblemAsync(f.KioskId, 7));
        Assert.AreEqual(Hidden, await ProblemAsync(f.KioskId, 7, temporary: true));
        Assert.AreEqual(Hidden, await ProblemAsync(Guid.NewGuid(), 0), "another kiosk's id");
        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 1, show)).Data, "set up there without sign-in");
        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 7, Guid.NewGuid())).Data, "another show");

        // Removed from the screens, in a page or a copied address that is still open.
        await using (ApplicationDbContext ctx = new(f.Options))
        {
            foreach (ClientProjectionSettings row in await ctx.ClientProjectionSettings.ToListAsync())
            {
                row.IsActive = false;
            }

            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(Hidden, await ProblemAsync(f.KioskId, 0));
        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 1, show, isTemporary: true)).Data, "played there on purpose");

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            (await ctx.Clients.SingleAsync(x => x.Id == f.KioskId)).SignInEnabled = false;
            await ctx.SaveChangesAsync();
        }

        Assert.IsNull((await f.Sessions.GetScreenAsync(f.KioskId, 0, show)).Data, "sign-in is off");
    }

    [TestMethod]
    public void NewKiosksAndScreens_HaveNoSignIn()
    {
        Assert.IsFalse(new Client().SignInEnabled);
        Assert.AreEqual(KioskSignInMode.Off, new ClientProjectionSettings().SignInMode);
    }
}
