using Lanyard.Application.Services;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// The arena TV through a whole laser game. There's no laser system on this PC, so the scores come in
// where a kiosk's would, and everything after that is real: the server working out what to show, and
// the kiosk showing it. "Get ready" and the winner are judged because they fill the screen.
[TestClass]
[TestCategory(Category)]
public class ArenaScreenScenario : VirtualKioskScenario
{
    private static readonly SKColor GetReadyColour = SKColor.Parse("#17171C");
    private static readonly SKColor RedTeamColour = SKColor.Parse("#CC1B33");
    private static readonly SKColor GreenTeamColour = SKColor.Parse("#2CC673");

    [TestMethod(DisplayName = "Shows a laser game on the arena screen, and who won")]
    public Task LaserGame() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowDashboardAsync(clientId, new LaserArenaScreenWidget { ClientId = clientId });

        // The kiosk says there's no game on more than once as it connects, and each of those would end
        // a game started before it. So wait for the screen to be up and the kiosk to have gone quiet.
        ILaserGameStatusStore statuses = Server.Services.GetRequiredService<ILaserGameStatusStore>();
        IProjectionProgramRunnerService shows = Server.Services.GetRequiredService<IProjectionProgramRunnerService>();
        await WaitUntilAsync("the arena screen to be up, with no game on", TimeSpan.FromSeconds(60), () => Task.FromResult(
            shows.GetRunningState(clientId, 0) is not null
            && statuses.TryGetStatus(clientId, out LaserGameStatusDTO? status)
            && DateTime.UtcNow - status!.LastUpdateUtc > TimeSpan.FromSeconds(5)));

        await PublishAsync(clientId, GameStatus.GetReady, 0, 0);
        await SeeAsync(GetReadyColour, "Get ready, before the game");

        await PublishAsync(clientId, GameStatus.InGame, 5400, 3100);
        await WaitUntilAsync("the live scores", TimeSpan.FromSeconds(30), () => Task.FromResult(IsShowingBothTeams()));
        await Task.Delay(TimeSpan.FromSeconds(2));

        using (DesktopScreenshot live = Desktop.TakeScreenshot())
        {
            KeepPicture(live, "The game, with Red ahead");
        }

        await PublishAsync(clientId, GameStatus.NotStarted, 5400, 3100);
        await SeeAsync(RedTeamColour, "Red wins, filling the screen");
    });

    // Each team's total is a block of its colour down the side, about a tenth of the screen, and its
    // columns add more.
    private static bool IsShowingBothTeams()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(RedTeamColour) > 0.08 && screen.ShareOf(GreenTeamColour) > 0.08;
    }

    private Task PublishAsync(Guid clientId, GameStatus status, int red, int green) =>
        Server.AsAdminAsync(async services =>
        {
            await services.GetRequiredService<ILaserGameStatusIngestService>().IngestAsync(clientId, Status(clientId, status, red, green));

            return true;
        });

    private static LaserGameStatusDTO Status(Guid clientId, GameStatus status, int red, int green) => new()
    {
        ClientId = clientId,
        Status = status,
        TotalTimeSeconds = status == GameStatus.GetReady ? 0 : 600,
        TimeRemainingSeconds = status == GameStatus.InGame ? 240 : 0,
        PlayerCount = 4,
        PlayerScores = status == GameStatus.GetReady ? [] :
        [
            new PlayerScoreDTO { GunId = 1, Team = Team.Red, Score = red, Accuracy = 31 },
            new PlayerScoreDTO { GunId = 2, Team = Team.Red, Score = red / 2, Accuracy = 24 },
            new PlayerScoreDTO { GunId = 3, Team = Team.Green, Score = green, Accuracy = 27 },
            new PlayerScoreDTO { GunId = 4, Team = Team.Green, Score = green / 2, Accuracy = 19 }
        ]
    };
}
