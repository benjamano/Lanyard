using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class SelfTestScenario : VirtualKioskScenario
{
    private const string Camera = "fake_device_0";
    private const string Unplugged = "Unplugged webcam";
    private const int Beep = 880;

    [TestMethod(DisplayName = "Tests itself at night: beeps only when that was picked, and leaves a camera on screen alone")]
    public Task Nightly() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await PlugInCameraAsync(clientId);

        await using (ApplicationDbContext ctx = await Server.OpenDatabaseAsync())
        {
            // The kiosk app sends the cameras Windows has before each test of them. The pretend one is only
            // in a browser, so the app never lists it: the database keeps it listed.
            await ctx.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION keep_fake_camera() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW."IsActive" := true; RETURN NEW; END $$;
                CREATE TRIGGER keep_fake_camera BEFORE UPDATE ON "ClientAvailableVideoDevices"
                    FOR EACH ROW WHEN (NEW."DeviceName" = 'fake_device_0') EXECUTE FUNCTION keep_fake_camera();
                """);

            // An app that was published but not installed doesn't know its version.
            (await ctx.Clients.SingleAsync(x => x.Id == clientId)).ReportedClientVersion = SelfTestPicks.MinimumClientVersion;
            ctx.ClientAvailableVideoDevices.AddRange(new[] { Camera, Unplugged }.Select(x =>
                new ClientAvailableVideoDevice { Id = Guid.NewGuid(), ClientId = clientId, DeviceName = x, IsActive = true }));
            await ctx.SaveChangesAsync();
        }

        await ShowDashboardAsync(clientId, new LiveCaptureWidget { ClientId = clientId, DeviceName = Camera, FillTile = true, GridW = 12, GridH = 6 });
        await WaitUntilAsync("the camera, on a dashboard", TimeSpan.FromSeconds(90), () => Task.FromResult(ShowsCamera()));

        using SoundRecorder recorder = SoundRecorder.Start();

        KioskSelfTestRunView quiet = Require(await Server.AsAdminAsync(services =>
            services.GetRequiredService<IKioskSelfTestService>().RunAsync(clientId, SelfTestParts.Speakers)), "Testing the speakers");
        Assert.AreEqual(ClientSelfTestStatus.Completed, quiet.Status, quiet.Error);
        CollectionAssert.AreEqual(new[] { SelfTestCheckKeys.GroupAudio }, quiet.Groups.Select(x => x.Group).ToArray(), "Only the speakers were picked.");

        // The next whole minute but one, by the venue's clock, as if somebody had typed it in.
        TimeOnly at = TimeOnly.FromDateTime(RotaTime.ToVenueLocal(DateTime.UtcNow.AddMinutes(2)));
        const SelfTestParts picked = SelfTestParts.Speakers | SelfTestParts.Beep | SelfTestParts.Shows | SelfTestParts.Screens | SelfTestParts.Camera;
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IKioskSelfTestService>()
            .SetNightlyAsync(clientId, new KioskNightlyTestChoices(true, false, new TimeOnly(at.Hour, at.Minute), picked))), "Turning the nightly test on");

        KioskSelfTestRunView? nightly = null;
        await WaitUntilAsync("the nightly test to run by itself", TimeSpan.FromMinutes(6), async () =>
        {
            Assert.IsTrue(ShowsCamera(), "The camera's picture went away while the kiosk was being tested.");
            nightly = Require(await Server.AsAdminAsync(services => services.GetRequiredService<IKioskSelfTestService>().GetHistoryAsync(clientId)), "Reading the results")
                .SingleOrDefault(x => x.IsNightly);
            return nightly is not null;
        });

        foreach (KioskSelfTestCheckView check in nightly!.Groups.SelectMany(x => x.Checks))
        {
            Note($"{check.Title}: {check.Outcome}. {check.Detail}");
        }

        Assert.AreEqual(ClientSelfTestStatus.Completed, nightly.Status, nightly.Error);
        CollectionAssert.AreEqual(
            new[] { SelfTestCheckKeys.GroupAudio, SelfTestCheckKeys.GroupWebView2, SelfTestCheckKeys.GroupDisplays, SelfTestCheckKeys.GroupCamera },
            nightly.Groups.Select(x => x.Group).ToArray());
        Assert.AreEqual(0, nightly.Count(SelfTestOutcome.Fail), "Nothing is wrong with this PC.");
        Assert.AreEqual(SelfTestOutcome.Pass, nightly.Groups.Single(x => x.Group == SelfTestCheckKeys.GroupCamera).Checks.Single().Outcome);

        await using (ApplicationDbContext ctx = await Server.OpenDatabaseAsync())
        {
            Assert.IsFalse((await ctx.ClientAvailableVideoDevices.SingleAsync(x => x.ClientId == clientId && x.DeviceName == Unplugged)).IsActive,
                "The kiosk should send which cameras are plugged in before they're tested.");
        }

        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.IsTrue(ShowsCamera(), "The camera's picture went away after the test.");

        using (DesktopScreenshot screen = Desktop.TakeScreenshot())
        {
            KeepPicture(screen, "After the nightly test, the camera is still on screen");
        }

        // One beep, a second long: the nightly test's. The first test was asked not to.
        List<SoundStretch> beeps = [.. recorder.Stop(Path.Combine(Folder, "sound.wav")).Stretches(Beep).Where(x => x.Tone == Beep)];
        Note($"Beeps heard: {(beeps.Count == 0 ? "none" : string.Join(", ", beeps))}");
        Assert.HasCount(1, beeps);
        Assert.IsTrue(beeps[0].Length > TimeSpan.FromSeconds(0.8) && beeps[0].Length < TimeSpan.FromSeconds(1.2), $"The beep lasted {beeps[0].Length.TotalSeconds:0.00} seconds.");
    });

    private static bool ShowsCamera()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        return screen.ShareOf(FakeCamera.Colour) > 0.8;
    }
}
