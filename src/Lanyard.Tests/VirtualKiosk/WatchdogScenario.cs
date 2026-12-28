using System.Diagnostics;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class WatchdogScenario : VirtualKioskScenario
{
    private static readonly SKColor Purple = SKColor.Parse("#5B2A86");

    [TestMethod(DisplayName = "Comes back by itself after a crash, and after a restart from the server")]
    public Task ComesBack() => RunAsync(async () =>
    {
        // Paired on its own first: started by the Watchdog, the app prints its code in a window of
        // its own, where the test can't read it.
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Purple, "Open today", TimeSpan.FromSeconds(30)));
        await SeeAsync(Purple, "Paired and showing its show");
        await kiosk.KillAsync();

        // From here on it's a venue PC being switched on.
        StartKiosk("LanyardClient.Watchdog.exe");
        int first = await WaitForNextClientAsync(kiosk.Id);
        await SeeAsync(Purple, "Switched on again: straight back to its show, without pairing");

        await WaitUntilConnectedAsync(clientId);
        await WaitForHealthReportAsync(clientId);

        DateTime crashed = DateTime.UtcNow;
        Process.GetProcessById(first).Kill();
        int second = await WaitForNextClientAsync(first);
        await SeeAsync(Purple, "After a crash: the Watchdog has brought it back");
        Note($"Back on screen {(DateTime.UtcNow - crashed).TotalSeconds:0} seconds after a crash.");

        await WaitUntilConnectedAsync(clientId);
        await WaitForTimelineAsync(clientId, crashed, KioskTimelineKind.AppCrashed);

        DateTime restarted = DateTime.UtcNow;
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().RestartClientAsync(clientId, ClientRestartType.Application)), "Restarting the kiosk from the server");
        await WaitForNextClientAsync(second);
        await SeeAsync(Purple, "After a restart from the server");
        Note($"Back on screen {(DateTime.UtcNow - restarted).TotalSeconds:0} seconds after a restart from the server.");

        KioskTimelineEntry asked = await WaitForTimelineAsync(clientId, restarted, KioskTimelineKind.AppRestarted);
        Assert.AreEqual("App restarted from Lanyard", asked.What);
        Assert.IsFalse(asked.IsProblem);
    });

    // A restart is worked out from the reports either side of it.
    private Task WaitForHealthReportAsync(Guid clientId) => WaitUntilAsync("the kiosk to report its health", TimeSpan.FromSeconds(60), async () =>
    {
        await using ApplicationDbContext ctx = await Server.OpenDatabaseAsync();
        return await ctx.ClientHealthSnapshots.AnyAsync(x => x.ClientId == clientId);
    });

    // The kiosk says why it restarted with its health report, up to 30 seconds after it's back.
    private async Task<KioskTimelineEntry> WaitForTimelineAsync(Guid clientId, DateTime since, KioskTimelineKind kind)
    {
        KioskTimelineEntry? found = null;

        await WaitUntilAsync($"{kind} to be on the kiosk's timeline", TimeSpan.FromSeconds(90), async () =>
        {
            Result<KioskTimeline> timeline = await Server.AsAdminAsync(services =>
                services.GetRequiredService<IKioskTimelineService>().GetAsync(clientId, since.AddSeconds(-1), DateTime.UtcNow));

            found = Require(timeline, "Reading the kiosk's timeline").Entries.FirstOrDefault(x => x.Kind == kind);
            return found is not null;
        });

        Note($"On its timeline: {found!.What}. {found.Detail}.");
        return found;
    }

    // The process id of the kiosk app once it's not the one before, which Windows can go on listing
    // for a moment after it has closed.
    private static async Task<int> WaitForNextClientAsync(int previous)
    {
        int found = 0;

        await WaitUntilAsync("the Watchdog to start the kiosk app", TimeSpan.FromSeconds(30), () =>
        {
            found = Process.GetProcessesByName(KioskProfile.ClientProcessName).Select(x => x.Id).FirstOrDefault(x => x != previous);
            return Task.FromResult(found != 0);
        });

        return found;
    }
}
