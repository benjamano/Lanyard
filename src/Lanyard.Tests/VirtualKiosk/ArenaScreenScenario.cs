using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// The arena TV through a whole laser game. There's no laser system on this PC, so the scores come in
// where a kiosk's would, and everything after that is real: the server working out what to show, and
// the kiosk showing it. "Get ready" and the winner are judged because they fill the screen, and the code to
// scan by how much of it is dark, white and the winner's colour.
[TestClass]
[TestCategory(Category)]
public class ArenaScreenScenario : VirtualKioskScenario
{
    private static readonly SKColor GetReadyColour = SKColor.Parse("#17171C");
    private static readonly SKColor RedTeamColour = SKColor.Parse("#CC1B33");
    private static readonly SKColor GreenTeamColour = SKColor.Parse("#2CC673");

    [TestMethod(DisplayName = "Shows a laser game on the arena screen, who won, and the code to scan")]
    public Task LaserGame() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await SwitchPhoneResultsOnAsync(clientId);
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

        // Over a few seconds, as a narrow last digit can look whole when a wide one wouldn't.
        for (int look = 0; look < 3; look++)
        {
            using DesktopScreenshot live = Desktop.TakeScreenshot();
            bool whole = IsShowingTheWholeClock(live);

            if (look == 0 || !whole)
            {
                KeepPicture(live, "The game, with Red ahead and over 14 minutes left");
            }

            Assert.IsTrue(whole, "The clock is missing, or runs off the side of its panel.");
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        await PublishAsync(clientId, GameStatus.NotStarted, 5400, 3100);
        await SeeAsync(RedTeamColour, "Red wins, filling the screen");

        await WaitUntilAsync("the code to scan, filling the screen", TimeSpan.FromSeconds(45), () => Task.FromResult(IsShowingTheCode(fillingTheScreen: true)));

        using (DesktopScreenshot code = Desktop.TakeScreenshot())
        {
            KeepPicture(code, "The code to scan, after the final scores");
        }

        await WaitUntilAsync("the code beside the Hall of Fame", TimeSpan.FromSeconds(90), () => Task.FromResult(IsShowingTheCode(fillingTheScreen: false)));
        await Task.Delay(TimeSpan.FromSeconds(2));

        using DesktopScreenshot beside = Desktop.TakeScreenshot();
        KeepPicture(beside, "The code beside the Hall of Fame, until the next game");
    });

    private Task SwitchPhoneResultsOnAsync(Guid clientId) =>
        Server.AsAdminAsync(async services =>
        {
            await using ApplicationDbContext ctx = await services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContextAsync();
            Client client = await ctx.Clients.SingleAsync(x => x.Id == clientId);
            client.LocationId = ApplicationDbContext.SeedIpswichLocationId;
            ctx.LocationFeatureSettings.Add(new LocationFeatureSetting { LocationId = ApplicationDbContext.SeedIpswichLocationId, Feature = CompanyFeature.PhoneResults, IsEnabled = true });
            await ctx.SaveChangesAsync();

            return true;
        });

    // Filling the screen, it's a dark panel over a third of it with a band in the winner's red, and the
    // code on white. Beside the Hall of Fame it's a narrower dark panel, and the red has gone.
    private static bool IsShowingTheCode(bool fillingTheScreen)
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();
        double dark = screen.ShareOf(GetReadyColour), red = screen.ShareOf(RedTeamColour);

        return fillingTheScreen
            ? dark is > 0.3 and < 0.45 && red is > 0.05 and < 0.12 && screen.ShareOf(SKColors.White) > 0.25
            : dark is > 0.12 and < 0.3 && red < 0.01;
    }

    // Each team's total is a block of its colour down the side, about a tenth of the screen, and its
    // columns add more.
    private static bool IsShowingBothTeams()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(RedTeamColour) > 0.08 && screen.ShareOf(GreenTeamColour) > 0.08;
    }

    // The clock is white at the top of the dark panel down the left, which is 540 wide with the first
    // team's block starting 330 down. The panel cuts off whatever runs past its edge, so a clock that
    // fits leaves the last of it plain.
    private static bool IsShowingTheWholeClock(DesktopScreenshot screen) =>
        screen.ShareOf(SKColors.White, new SKRectI(50, 50, 516, 220)) > 0.1
        && screen.ShareOf(GetReadyColour, new SKRectI(518, 40, 538, 320)) > 0.99;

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
        TotalTimeSeconds = status == GameStatus.GetReady ? 0 : 900,
        TimeRemainingSeconds = status == GameStatus.InGame ? 888 : 0,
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
