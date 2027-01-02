using System.Diagnostics;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A kiosk staff sign in on. Its show is one blue scene, so any blue on the screen while nobody is
// signed in is something that should have been hidden. Everything on the sign-in screen is centred,
// so what to press is given as a distance from the middle.
[TestClass]
[TestCategory(Category)]
public class KioskSignInScenario : VirtualKioskScenario
{
    private const string Pin = "1379";

    // Room for a stray pixel on the edge of a letter that happens to come close to a colour.
    private const double NoneOfIt = 0.001;

    private static readonly SKColor Show = SKColor.Parse("#1B4F9C");

    // --ly-canvas and --ks-accent in kiosk-sign-in.css.
    private static readonly SKColor Canvas = SKColor.Parse("#F6F6F7");
    private static readonly SKColor Accent = SKColor.Parse("#3B45B5");

    [TestMethod(DisplayName = "Hides everything until somebody signs in with their PIN, and again when it's left alone")]
    public Task SignIn() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Show, "Staff notes", TimeSpan.FromMinutes(10)));
        await SeeAsync(Show, "Sign-in off: the show, as on any kiosk");

        await AskForSignInAsync(clientId);
        await SeeSignInAsync("Sign-in switched on: nothing but the sign-in button");

        await ChooseNameAsync();
        await TypePinAsync("9999");
        await Task.Delay(TimeSpan.FromSeconds(3));

        using (DesktopScreenshot wrong = Desktop.TakeScreenshot())
        {
            KeepPicture(wrong, "A wrong PIN");
            Assert.IsLessThan(NoneOfIt, wrong.ShareOf(Show), "A wrong PIN showed the show.");
        }

        await TypePinAsync(Pin);
        await SeeShowUnderTheBarAsync("Signed in: the show, under a bar with who it is");

        using (DesktopScreenshot screen = Desktop.TakeScreenshot())
        {
            Desktop.Click(screen.Width - 60, 24);
        }

        await SeeSignInAsync("Signed out with the button");

        await ChooseNameAsync();
        await TypePinAsync(Pin);
        await SeeShowUnderTheBarAsync("Signed in again");

        Stopwatch alone = Stopwatch.StartNew();
        await SeeSignInAsync("Left alone for a minute: signed out", TimeSpan.FromSeconds(90));
        Note($"Signed out {alone.Elapsed.TotalSeconds:0} seconds after it was last used (set to 1 minute).");
        Assert.IsGreaterThan(45, alone.Elapsed.TotalSeconds, "It signed out long before the minute was up.");
    });

    // Two widgets of one colour each, side by side: one chosen to show before sign-in, and one nobody chose.
    [TestMethod(DisplayName = "Shows only the chosen widgets before sign-in, and pressing one asks who it is")]
    public Task ChosenWidgets() => RunAsync(async () =>
    {
        SKColor everybody = SKColor.Parse("#C4560A");
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowDashboardAsync(clientId, Band(everybody, 0, KioskWidgetAudience.Always), Band(Show, 6, KioskWidgetAudience.SignedIn));
        await SeeWidgetsAsync("Sign-in off: both widgets, as on any kiosk", everybody, staffToo: true);

        await AskForSignInAsync(clientId, mode: KioskSignInMode.ChosenWidgets);
        await SeeWidgetsAsync("Signed out: only the chosen widget, under a bar with Sign in", everybody, staffToo: false);
        await Task.Delay(TimeSpan.FromSeconds(4));

        using (DesktopScreenshot screen = Desktop.TakeScreenshot())
        {
            Desktop.Click(screen.Width / 4, 120);
        }

        await ChooseNameAsync(isOpen: true);
        await TypePinAsync(Pin);
        await SeeWidgetsAsync("Signed in by pressing the widget: both", everybody, staffToo: true);

        using (DesktopScreenshot screen = Desktop.TakeScreenshot())
        {
            Desktop.Click(screen.Width - 60, 24);
        }

        await SeeWidgetsAsync("Signed out again: only the chosen one", everybody, staffToo: false);
    });

    // The button is set to work signed out, which a rule's button never does.
    [TestMethod(DisplayName = "Runs an automation rule from a button, once somebody has signed in")]
    public Task RuleButton() => RunAsync(async () =>
    {
        SKColor everybody = SKColor.Parse("#C4560A");
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        AutomationRule rule = new()
        {
            Id = Guid.NewGuid(), CompanyId = await KioskTestSupport.GetSeedCompanyIdAsync(Server), Name = "Lights down", TriggerClientId = clientId,
            TriggerType = AutomationTriggerType.ButtonPress, IsActive = true, IsEnabled = true, CreateDate = DateTime.UtcNow,
            Actions = [new AutomationRuleAction
            {
                Id = Guid.NewGuid(), ActionType = AutomationActionTypes.DmxSceneControl, IsActive = true,
                ParametersJson = $"{{\"TargetClientId\":\"{clientId}\",\"Operation\":\"StopAllScenes\"}}"
            }]
        };

        await ChangeAsync(async db => await db.AddAsync(rule));
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IAutomationRuleService>().SetEngineEnabledAsync(true)), "Turning automation on");

        TextAreaWidget always = Band(everybody, 6, KioskWidgetAudience.Always);
        TextAreaWidget staff = Band(Show, 6, KioskWidgetAudience.SignedIn);
        (always.GridH, staff.GridH, staff.GridY) = (3, 3, 3);
        await ShowDashboardAsync(clientId, always, staff, new ButtonWidget
        {
            Label = rule.Name, ActionType = ButtonActionType.RunAutomationRule, AutomationRuleId = rule.Id,
            GridW = 6, GridH = 6, KioskAudience = KioskWidgetAudience.Always, UsableSignedOut = true
        });
        await AskForSignInAsync(clientId, mode: KioskSignInMode.ChosenWidgets);
        await SeeWidgetsAsync("Signed out: the button, under a bar with Sign in", everybody, staffToo: false);
        await Task.Delay(TimeSpan.FromSeconds(4));

        PressTheButton();
        await ChooseNameAsync(isOpen: true);
        await TypePinAsync(Pin);
        await SeeWidgetsAsync("Signed in by pressing the button", everybody, staffToo: true);
        Assert.IsEmpty(await RunsAsync(), "The rule ran before anybody was signed in.");

        await Task.Delay(TimeSpan.FromSeconds(2));
        PressTheButton();
        await WaitUntilAsync("the rule to have run", TimeSpan.FromSeconds(20), async () => (await RunsAsync()).Count > 0);

        using DesktopScreenshot after = Desktop.TakeScreenshot();
        KeepPicture(after, "The rule's button, after pressing it");

        AutomationRuleExecution run = (await RunsAsync()).Single();
        Assert.IsTrue(run.OverallSuccess, "The rule ran, but didn't work.");
        Assert.AreEqual("Button pressed by Amy Foster", run.TriggerEvent);

        void PressTheButton()
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            Desktop.Click(screen.Width / 4, 150);
        }

        async Task<List<AutomationRuleExecution>> RunsAsync()
        {
            await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
            return await db.Set<AutomationRuleExecution>().AsNoTracking().Where(x => x.AutomationRuleId == rule.Id).ToListAsync();
        }
    });

    private static TextAreaWidget Band(SKColor colour, int x, KioskWidgetAudience audience) => new()
    {
        Content = $"<p style=\"background-color:{DesktopScreenshot.Describe(colour)};font-size:300px\">&nbsp;</p>",
        GridX = x, GridY = 0, GridW = 6, GridH = 6, KioskAudience = audience
    };

    private async Task SeeWidgetsAsync(string caption, SKColor everybody, bool staffToo)
    {
        await WaitUntilAsync($"\"{caption}\"", TimeSpan.FromSeconds(60), () =>
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            double staff = screen.ShareOf(Show);

            return Task.FromResult(screen.ShareOf(everybody) > 0.05 && (staffToo ? staff > 0.05 : staff < NoneOfIt)
                && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null);
        });

        using DesktopScreenshot seen = Desktop.TakeScreenshot();
        KeepPicture(seen, caption);
    }

    // Nothing is pressed on the screen here: the test is the phone, and reads the code off the picture.
    [TestMethod(DisplayName = "Signs in with a phone on a screen with no touchscreen or mouse")]
    public Task Phone() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Show, "Staff notes", TimeSpan.FromMinutes(10)));
        await AskForSignInAsync(clientId, withPhone: true);

        string first = await SeeCodeAsync("Signed out: a code to scan, and no button");
        await WaitUntilAsync("the code to change", TimeSpan.FromSeconds(45), () => Task.FromResult(ReadCode() is string next && next != first));

        await ScanAsync(await SeeCodeAsync("A new code half a minute later"));
        await SeeShowUnderTheBarAsync("Signed in with the phone");

        await Task.Delay(TimeSpan.FromSeconds(40));
        IKioskSessionService sessions = Server.Services.GetRequiredService<IKioskSessionService>();
        Guid signIn = sessions.OfPerson("kiosk-amy")!.SignInId;
        Assert.IsNotNull(sessions.KeepPersonSignedIn("kiosk-amy", signIn));
        await Task.Delay(TimeSpan.FromSeconds(40));
        await SeeShowUnderTheBarAsync("Still signed in after Stay signed in on the phone");

        await SeeCodeAsync("Not kept signed in again: signed out", TimeSpan.FromSeconds(60));

        await ScanAsync(await SeeCodeAsync("Ready for the next person"));
        await SeeShowUnderTheBarAsync("Signed in again");
        await sessions.SignOutPersonAsync("kiosk-amy", sessions.OfPerson("kiosk-amy")!.SignInId);
        await SeeCodeAsync("Signed out from the phone");
    });

    [TestMethod(DisplayName = "Covers a signed-in screen when the network goes down, and asks again afterwards")]
    public Task Outages() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().UpdateOfflineFallbackSettingsAsync(clientId, enabled: true, offlineAfterSeconds: 10, cacheLimitMb: 512)),
            "Saving the offline settings");
        await ShowAsync(clientId, new TestScene(Show, "Staff notes", TimeSpan.FromMinutes(10)));
        await AskForSignInAsync(clientId);
        await SeeSignInAsync("Before: nobody signed in");
        await ChooseNameAsync();
        await TypePinAsync(Pin);
        await SeeShowUnderTheBarAsync("Before: signed in");

        Stopwatch down = Stopwatch.StartNew();
        Cable.Unplug();
        await WaitUntilAsync("the screen to be covered", TimeSpan.FromSeconds(30), () => Task.FromResult(IsCovered()));
        Note($"Covered {down.Elapsed.TotalSeconds:0} seconds after the network went down.");

        // Well past when the kiosk goes over to what it has saved, which closes its other windows.
        while (down.Elapsed < TimeSpan.FromSeconds(75))
        {
            Assert.IsTrue(IsCovered(), $"{down.Elapsed.TotalSeconds:0} seconds after the network went down, something other than the cover was on the screen.");
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        using (DesktopScreenshot covered = Desktop.TakeScreenshot())
        {
            KeepPicture(covered, "Network down for over a minute: still covered, with no desktop showing");
        }

        Cable.PlugIn();
        await WaitUntilConnectedAsync(clientId);
        await SeeSignInAsync("Network back: signed out");

        await ChooseNameAsync();
        await TypePinAsync(Pin);
        await SeeShowUnderTheBarAsync("Signed in after the network came back");

        await ReleaseNewServerAsync(TimeSpan.FromSeconds(5));
        await SeeSignInAsync("A new version of the server: signed out", TimeSpan.FromSeconds(90));

        await ChooseNameAsync();
        await TypePinAsync(Pin);
        await SeeShowUnderTheBarAsync("Signed in on the new server");

        kiosk = await RestartAsync(kiosk, clientId);
        await SeeSignInAsync("The kiosk app restarted: signed out");

        // Its sign-in page can't open without the server, so there is nothing to cover itself.
        Cable.Unplug();
        await kiosk.KillAsync();
        kiosk = StartKiosk();
        await kiosk.Output.WaitForAsync("playing cached content", TimeSpan.FromSeconds(90));
        await WaitUntilAsync("the saved cover", TimeSpan.FromSeconds(30), () =>
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();

            return Task.FromResult(screen.ShareOf(SKColors.White) > 0.8 && screen.ShareOf(Show) < NoneOfIt
                && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null);
        });

        using (DesktopScreenshot started = Desktop.TakeScreenshot())
        {
            KeepPicture(started, "Started while the network is down: says it can't reach Lanyard, with no desktop showing");
        }

        Cable.PlugIn();
        await WaitUntilConnectedAsync(clientId);
        await SeeSignInAsync("Network back: ready to sign in");
    });

    // Turns sign-in on for the kiosk's screen, as its settings page does, with somebody clocked in
    // who has a PIN.
    private async Task AskForSignInAsync(Guid clientId, bool withPhone = false, KioskSignInMode mode = KioskSignInMode.HideEverything)
    {
        int locationId = ApplicationDbContext.SeedIpswichLocationId;

        await ChangeAsync(async db =>
        {
            db.Users.Add(new UserProfile
            {
                Id = "kiosk-amy", UserName = "kiosk-amy", NormalizedUserName = "KIOSK-AMY", Email = "amy@example.com", NormalizedEmail = "AMY@EXAMPLE.COM",
                FirstName = "Amy", LastName = "Foster", SecurityStamp = Guid.NewGuid().ToString("N")
            });
            db.UserLocationMemberships.Add(new UserLocationMembership { UserId = "kiosk-amy", LocationId = locationId, CreateDate = DateTime.UtcNow });
            db.TimeEntries.Add(new TimeEntry
            {
                Id = Guid.NewGuid(), UserId = "kiosk-amy", LocationId = locationId, IsActive = true,
                ClockInUtc = DateTime.UtcNow.AddHours(-1), ClockInMethod = ClockMethod.Pin, CreateDate = DateTime.UtcNow
            });
            (await db.Clients.SingleAsync(x => x.Id == clientId)).LocationId = locationId;
        });

        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClockInPinService>().SetOwnPinAsync("kiosk-amy", Pin)), "Setting the PIN");
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().SetClientSignInAsync(
            clientId, new(Enabled: true, WithPin: !withPhone, WithQr: withPhone, IdleMinutes: 1, [new KioskScreenSignIn(0, mode, HasInput: !withPhone)]))), "Turning sign-in on");
        await Server.Services.GetRequiredService<IKioskSessionService>().SettingsChangedAsync(clientId);
    }

    private static string? ReadCode()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(Show) < NoneOfIt && screen.ReadQrCode() is string address && address.Contains("/kiosk-sign-in/") ? address[(address.LastIndexOf('/') + 1)..] : null;
    }

    private async Task<string> SeeCodeAsync(string caption, TimeSpan? timeout = null)
    {
        string? code = null;
        await WaitUntilAsync($"\"{caption}\"", timeout ?? TimeSpan.FromSeconds(60), () => Task.FromResult((code = ReadCode()) is not null));
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        KeepPicture(screen, caption);

        return code!;
    }

    private Task ScanAsync(string code) => Server.AsAdminAsync(async services =>
    {
        Result<KioskPhoneSignIn> result = await services.GetRequiredService<IKioskSignInService>().SignInWithQrAsync(code, null, "kiosk-amy");
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result;
    });

    private async Task ChooseNameAsync(bool isOpen = false)
    {
        if (!isOpen)
        {
            PressFromTheMiddle(0, 33);
        }

        await Task.Delay(TimeSpan.FromSeconds(2));

        // The list is centred too, so where a name is depends on how many there are.
        await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
        List<string> names = [.. (await PeopleAtLocation.TodayAsync(db, ApplicationDbContext.SeedIpswichLocationId, DateTime.UtcNow)).Select(x => x.UserId)];
        int fromTheTop = 25 + 48 + (56 * names.IndexOf("kiosk-amy")) + 28;
        PressFromTheMiddle(0, fromTheTop - ((98 + (56 * names.Count)) / 2));
        await Task.Delay(TimeSpan.FromSeconds(1));
    }

    private static async Task TypePinAsync(string pin)
    {
        foreach (char digit in pin)
        {
            int key = digit - '1';
            PressFromTheMiddle((key % 3 - 1) * 120, -56 + (key / 3 * 70));
            await Task.Delay(TimeSpan.FromMilliseconds(400));
        }

        PressFromTheMiddle(0, 222);
    }

    private static void PressFromTheMiddle(int right, int down)
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        Desktop.Click((screen.Width / 2) + right, (screen.Height / 2) + down);
    }

    private async Task SeeSignInAsync(string caption, TimeSpan? timeout = null)
    {
        await WaitUntilAsync($"\"{caption}\"", timeout ?? TimeSpan.FromSeconds(60), () => Task.FromResult(IsSignedOut(button: true)));
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        KeepPicture(screen, caption);

        // The page is drawn before it can be pressed.
        await Task.Delay(TimeSpan.FromSeconds(4));
    }

    // Not SeeAsync, which wants the colour right up to the top edge, where the bar is.
    private async Task SeeShowUnderTheBarAsync(string caption)
    {
        await WaitUntilAsync($"\"{caption}\"", TimeSpan.FromSeconds(30), () =>
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();

            return Task.FromResult(screen.ShareOf(Show) > 0.6
                && screen.ShareOf(SKColors.White, new SKRectI(0, 0, screen.Width, 46)) > 0.8
                && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null);
        });

        using DesktopScreenshot seen = Desktop.TakeScreenshot();
        KeepPicture(seen, caption);
    }

    private static bool IsCovered() => IsSignedOut(button: false);

    // The sign-in screen and the cover are the same but for the button.
    private static bool IsSignedOut(bool button)
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        int x = screen.Width / 2, y = (screen.Height / 2) + 33;
        double accent = screen.ShareOf(Accent, new SKRectI(x - 100, y - 20, x + 100, y + 20));

        return screen.ShareOf(Canvas) > 0.9 && screen.ShareOf(Show) < NoneOfIt && (button ? accent > 0.6 : accent < NoneOfIt)
            && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null;
    }
}
