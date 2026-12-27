using Lanyard.Application.Services;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskSignInServiceTests
{
    [TestMethod]
    public async Task RightPin_SignsIn_AndIsRecorded()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession session = await f.SignInAsync(page, f.Amy);

        Assert.AreEqual("Amy T.", session.DisplayName);
        KioskSignIn record = (await f.RecordsAsync()).Single();
        Assert.AreEqual(f.Amy.Id, record.UserId);
        Assert.AreEqual(f.Company.Id, record.CompanyId);
        Assert.IsNull(record.EndedAtUtc);
    }

    // --- One lockout, shared with clocking in ---

    [TestMethod]
    public async Task WrongPins_OnTheKioskAndTheClockInTablet_CountTogether()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual("That PIN isn't right. Try again.", (await f.SignIn.SignInWithPinAsync(page, f.Amy.Id, "0000")).Error);
        }

        await f.TimeEntries.ClockByPinAsync(f.Terminal.Id, f.Amy.Id, "0000");
        await f.TimeEntries.ClockByPinAsync(f.Terminal.Id, f.Amy.Id, "0000");

        // Locked on both, even with the right PIN; nobody else is.
        Assert.AreEqual("Too many wrong PINs. Try again in 30 seconds.", (await f.SignIn.SignInWithPinAsync(page, f.Amy.Id, KioskSignInFixture.AmyPin)).Error);
        Result<ClockActionResult> clock = await f.TimeEntries.ClockByPinAsync(f.Terminal.Id, f.Amy.Id, KioskSignInFixture.AmyPin);
        StringAssert.StartsWith(clock.Error, "Too many wrong PINs.");
        await f.SignInAsync(page, f.Ben);

        f.Clock.Advance(TimeSpan.FromSeconds(30));
        await f.SignInAsync(page, f.Amy);
        Assert.IsNull(f.Tokens.PinLockedUntil(f.Amy.Id));
    }

    [TestMethod]
    public async Task WrongPins_AcrossSeveralNames_LockTheScreen_WhateverIsTypedNext()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();

        for (int i = 0; i < 4; i++)
        {
            await f.SignIn.SignInWithPinAsync(page, f.Amy.Id, "0000");
            await f.SignIn.SignInWithPinAsync(page, f.Ben.Id, "0000");
        }

        // A right PIN clears Ben's own count, not the screen's.
        await f.SignInAsync(page, f.Ben);
        await f.SignIn.SignInWithPinAsync(page, f.Ben.Id, "0000");
        await f.SignIn.SignInWithPinAsync(page, f.Ben.Id, "0000");

        // A freshly opened page on the same screen doesn't get round it.
        Result<KioskSession> locked = await f.SignIn.SignInWithPinAsync(f.Page(), f.Ben.Id, KioskSignInFixture.BenPin);
        Assert.AreEqual("Too many wrong PINs. Try again in 10 minutes.", locked.Error);

        // The other screen still works, and so does this one later.
        await f.SignInAsync(f.Page(1), f.Ben);
        f.Clock.Advance(KioskPinThrottle.Window);
        await f.SignInAsync(page, f.Ben);
    }

    [TestMethod]
    public async Task RightPin_AmongManySentAtOnce_IsNotAccepted()
    {
        TestClock clock = new(new DateTime(2026, 12, 28, 10, 0, 0));
        TerminalEphemeralTokenService tokens = new(clock);
        Mock<IClockInPinService> pins = new();
        pins.Setup(x => x.GetStatusAsync("amy")).ReturnsAsync(Result<ClockInPinStatus>.Ok(new ClockInPinStatus(true, clock.UtcNow)));
        pins.Setup(x => x.VerifyPinAsync("amy", "1234")).ReturnsAsync(() =>
        {
            // Five wrong ones finish while this one is still being checked.
            for (int i = 0; i < 5; i++)
            {
                tokens.RegisterPinFailure("amy");
            }

            return Result<bool>.Ok(true);
        });

        Result<bool> result = await ClockInPinCheck.CheckAsync(pins.Object, tokens, clock.UtcNow,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "amy", "1234", "a kiosk", canScanInstead: false);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNotNull(tokens.PinLockedUntil("amy"));
    }

    [TestMethod]
    [DataRow("1234")]
    [DataRow("0000")]
    public async Task OnceTheScreenLocks_RightAndWrongPinsGetTheSameAnswer(string pin)
    {
        TestClock clock = new(new DateTime(2026, 12, 28, 10, 0, 0));
        TerminalEphemeralTokenService tokens = new(clock);
        Mock<IClockInPinService> pins = new();
        pins.Setup(x => x.GetStatusAsync("amy")).ReturnsAsync(Result<ClockInPinStatus>.Ok(new ClockInPinStatus(true, clock.UtcNow)));
        pins.Setup(x => x.VerifyPinAsync("amy", It.IsAny<string>())).ReturnsAsync((string _, string typed) => Result<bool>.Ok(typed == "1234"));
        tokens.RegisterPinFailure("amy");

        // The screen locked, from other people's names, while this PIN was being checked.
        Result<bool> result = await ClockInPinCheck.CheckAsync(pins.Object, tokens, clock.UtcNow,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "amy", pin, "a kiosk", canScanInstead: false,
            screenLockedUntil: () => clock.UtcNow.AddMinutes(10));

        Assert.AreEqual("Too many wrong PINs. Try again in 10 minutes.", result.Error);
    }

    [TestMethod]
    public async Task PinsAreUsed_OnlyWhileAKioskAsksForThem()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        Assert.IsTrue((await f.SignIn.AreKioskPinsUsedAsync()).Data);

        await f.ChangeAsync(async db => (await db.Clients.SingleAsync()).SignInWithPin = false);
        Assert.IsFalse((await f.SignIn.AreKioskPinsUsedAsync()).Data);

        await f.ChangeAsync(async db => { Client kiosk = await db.Clients.SingleAsync(); kiosk.SignInWithPin = true; kiosk.SignInEnabled = false; });
        Assert.IsFalse((await f.SignIn.AreKioskPinsUsedAsync()).Data);
    }

    // --- Who may try ---

    [TestMethod]
    public async Task WithoutTheKiosksToken_NoNamesAndNoSignIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Sessions.OpenPage(f.KioskId, 0, null);

        Assert.IsFalse((await f.SignIn.GetPeopleAsync(page)).IsSuccess);
        Assert.IsFalse((await f.SignIn.SignInWithPinAsync(page, f.Amy.Id, KioskSignInFixture.AmyPin)).IsSuccess);
    }

    [TestMethod]
    public async Task Names_AreTodaysStaff_AndNobodyElseCanBeTried()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        UserProfile off = await SchedulingTestHelpers.SeedUserAsync(f.Options, f.Location, "Cat");
        await f.Pins.SetOwnPinAsync(off.Id, "4321");
        KioskPage page = f.Page();

        Result<List<TerminalChecklistPerson>> people = await f.SignIn.GetPeopleAsync(page);

        CollectionAssert.AreEqual(new[] { "Amy T.", "Ben T." }, people.Data!.Select(x => x.DisplayName).ToArray());
        Assert.AreEqual("You're not on today's list.", (await f.SignIn.SignInWithPinAsync(page, off.Id, "4321")).Error);

        for (int i = 0; i < 6; i++)
        {
            await f.SignIn.SignInWithPinAsync(page, off.Id, "0000");
        }

        Assert.IsNull(f.Tokens.PinLockedUntil(off.Id), "Somebody not listed was locked out from the kiosk.");
    }

    [TestMethod]
    [DataRow("sign-in off")]
    [DataRow("PIN off")]
    [DataRow("nothing to press")]
    [DataRow("no location")]
    [DataRow("unpaired")]
    [DataRow("company switched off")]
    public async Task ScreensThatDoNotTakePins_GiveNoNames(string what)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await f.ChangeAsync(async ctx =>
        {
            Client kiosk = await ctx.Clients.SingleAsync();

            switch (what)
            {
                case "sign-in off": kiosk.SignInEnabled = false; break;
                case "PIN off": kiosk.SignInWithPin = false; break;
                case "no location": kiosk.LocationId = null; break;
                case "unpaired": ctx.ClientCredentials.Add(new ClientCredential { Id = Guid.NewGuid(), ClientId = f.KioskId, SecretHash = "x", IsActive = false }); break;
                case "company switched off": (await ctx.Companies.SingleAsync(x => x.Id == f.Company.Id)).IsActive = false; break;
                default: (await ctx.ClientProjectionSettings.SingleAsync(x => x.DisplayIndex == 0)).HasInput = false; break;
            }
        });

        Assert.IsFalse((await f.SignIn.GetPeopleAsync(f.Page())).IsSuccess);

        // A right and a wrong PIN get the same answer, so the screen can't be used to test them.
        string? right = (await f.SignIn.SignInWithPinAsync(f.Page(), f.Amy.Id, KioskSignInFixture.AmyPin)).Error;
        string? wrong = (await f.SignIn.SignInWithPinAsync(f.Page(), f.Amy.Id, "0000")).Error;
        Assert.IsNotNull(right);
        Assert.AreEqual(right, wrong);
        Assert.IsEmpty(await f.RecordsAsync());
    }
}
