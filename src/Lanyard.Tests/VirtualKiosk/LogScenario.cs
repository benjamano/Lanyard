using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

[TestClass]
[TestCategory(Category)]
public class LogScenario : VirtualKioskScenario
{
    private const string Started = "The kiosk app started";

    private static readonly SKColor Orange = SKColor.Parse("#B4530A");

    [TestMethod(DisplayName = "Still has its log from before its app was killed")]
    public Task LogSurvivesBeingKilled() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Orange, "Open today", TimeSpan.FromSeconds(30)));
        await SeeAsync(Orange, "Paired and showing its show");

        // The log is a second or so behind at most.
        await Task.Delay(TimeSpan.FromSeconds(2));
        await kiosk.KillAsync();
        DateTime off = DateTime.UtcNow;

        StartKiosk();
        await SeeAsync(Orange, "Started again");
        await WaitUntilConnectedAsync(clientId);

        KioskLogPageDTO before = await SearchAsync(clientId, new KioskLogSearchDTO { ToUtc = off, MaxLines = 500 });
        Assert.IsTrue(before.Lines.Any(x => x.Message.StartsWith(Started)), "Its first start isn't in the log.");
        Assert.IsTrue(before.Lines.Any(x => x.Message.Contains("Starting projection program")), "The show it opened before it was killed isn't in the log.");
        Note($"{before.Lines.Count} lines of its log from before it was killed were still there.");

        KioskLogPageDTO since = await SearchAsync(clientId, new KioskLogSearchDTO { FromUtc = off, Contains = Started });
        Assert.HasCount(1, since.Lines, "The second start should be in the log once.");
    });

    [TestMethod(DisplayName = "Carries on when it can't write its log")]
    public Task CantWriteItsLog() => RunAsync(async () =>
    {
        // A file where the folder should be, so nothing can be saved in it.
        await File.WriteAllTextAsync(KioskProfile.Logs, "In the way");

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowAsync(clientId, new TestScene(Orange, "Open today", TimeSpan.FromSeconds(30)));
        await SeeAsync(Orange, "Showing its show without a log");
        Assert.IsTrue(File.Exists(KioskProfile.Logs), "The kiosk could write its log after all, so this checked nothing.");
    });

    private async Task<KioskLogPageDTO> SearchAsync(Guid clientId, KioskLogSearchDTO search)
    {
        Result<KioskLogPageDTO> found = await Server.AsAdminAsync(services =>
            services.GetRequiredService<IClientDiagnosticsService>().SearchLogAsync(clientId, search, "Virtual kiosk"));

        return Require(found, "Searching the kiosk's log");
    }
}
