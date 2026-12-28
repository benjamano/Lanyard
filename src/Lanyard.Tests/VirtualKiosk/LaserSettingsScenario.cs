using System.Text;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame.Capture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// There's no laser tag system on this PC, so the kiosk replays what a real one sends when staff change the
// mode with its buttons and then start a game.
[TestClass]
[TestCategory(Category)]
public class LaserSettingsScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Knows the laser game's mode and length before it starts")]
    public Task SettingsBeforeAGame() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk(settings: new Dictionary<string, string> { ["LANYARD_CLIENT_REPLAY_FILE"] = await RecordAsync() });
        Guid clientId = await PairAsync(kiosk);
        ILaserGameStatusStore statuses = Server.Services.GetRequiredService<ILaserGameStatusStore>();

        Task SeeStatusAsync(string what, GameStatus status, GameMode mode) => WaitUntilAsync(what, TimeSpan.FromSeconds(200), () => Task.FromResult(
            statuses.TryGetStatus(clientId, out LaserGameStatusDTO? now) && now!.Status == status && now.GameMode == mode && now.TotalTimeSeconds == 600));

        await SeeStatusAsync("the server to hear 10 minutes of fast team", GameStatus.NotStarted, GameMode.FastTeam);
        await ShowDashboardAsync(clientId, new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true, GridW = 12, GridH = 6 });
        await WaitUntilAsync("the dashboard, with nothing in front of it", TimeSpan.FromSeconds(60), () => Task.FromResult(WidgetDashboardScenario.IsShowingTheWidgets()));

        await SeeStatusAsync("the server to hear it was changed to fast solo", GameStatus.NotStarted, GameMode.FastSolo);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.IsFalse(WidgetDashboardScenario.IsCountingDown(), "It was counting down before the game started.");

        using (DesktopScreenshot before = Desktop.TakeScreenshot())
        {
            KeepPicture(before, "The next game's mode and length, before it starts");
        }

        // The line under the time left is only drawn when the game's length is known.
        await SeeStatusAsync("the game to start as fast solo", GameStatus.InGame, GameMode.FastSolo);
        await WaitUntilAsync("the time left in the game", TimeSpan.FromSeconds(30), () => Task.FromResult(WidgetDashboardScenario.IsCountingDown()));

        using (DesktopScreenshot game = Desktop.TakeScreenshot())
        {
            KeepPicture(game, "The time left, out of 10 minutes");
        }

        await SeeStatusAsync("the length to be kept for the next game", GameStatus.NotStarted, GameMode.FastSolo);
    });

    private async Task<string> RecordAsync()
    {
        string path = Path.Combine(Folder, "settings.lanyardcap");
        await using LaserCaptureWriter writer = new(File.Create(path));
        await writer.WriteHeaderAsync(new LaserCaptureHeader { RecordedAtUtc = DateTime.UtcNow }, CancellationToken.None);

        // The dashboard has until the second change to come up.
        foreach ((int seconds, string payload) in new[]
        {
            (0, "4,@004   @01610  @0172,0"),
            (150, "4,@003   @01610  @0172,0"),
            (175, "4,@015,0"),
            (178, "1,14037,\"@003\",599,1"),
            (183, "4, ,0"),
            (205, "4,@014,0"),
            (220, "4, ,0")
        })
        {
            await writer.WritePacketAsync(new LaserCapturePacket(seconds * 1000L, "127.0.0.1", "127.0.0.1", Encoding.Latin1.GetBytes(payload)), CancellationToken.None);
        }

        return path;
    }
}
