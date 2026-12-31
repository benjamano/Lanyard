using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// The board's own timer is five minutes, so a change that shows within the time allowed here was sent
// to the kiosk as it happened. There's no laser system on this PC, so the game comes in where a
// kiosk's would.
[TestClass]
[TestCategory(Category)]
public class HallOfFameScenario : VirtualKioskScenario
{
    private static readonly TimeSpan StraightAway = TimeSpan.FromSeconds(20);

    [TestMethod(DisplayName = "Updates the Hall of Fame as a game ends, and as a gun is renamed")]
    public Task UpdatesStraightAway() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ChangeAsync(async db => (await db.Clients.SingleAsync(x => x.Id == clientId)).LocationId = ApplicationDbContext.SeedIpswichLocationId);
        await SaveGameAsync(clientId, new PlayerScoreDTO { GunId = 9, Team = Team.Green, Score = 100, Accuracy = 5 });
        await ShowDashboardAsync(clientId, new HallOfFameWidget { ClientId = clientId, Period = HallOfFamePeriod.AllTime, GridW = 12, GridH = 6 });

        using DesktopScreenshot before = await SeeCardAsync("The Hall of Fame with one score on it");

        await SaveGameAsync(clientId,
            new PlayerScoreDTO { GunId = 1, Team = Team.Red, Score = 5400, Accuracy = 31 },
            new PlayerScoreDTO { GunId = 2, Team = Team.Red, Score = 2700, Accuracy = 24 },
            new PlayerScoreDTO { GunId = 3, Team = Team.Green, Score = 3100, Accuracy = 27 },
            new PlayerScoreDTO { GunId = 4, Team = Team.Green, Score = 1550, Accuracy = 19 });
        await WaitUntilAsync("the game to be on the Hall of Fame", StraightAway, () => Task.FromResult(HasChangedFrom(before)));
        using DesktopScreenshot played = await SeeCardAsync("Straight after the game: gun 1 on top");

        await Server.AsAdminAsync(async services =>
        {
            IGunNameService guns = services.GetRequiredService<IGunNameService>();
            GunNameSheet sheet = Require(await guns.GetForKioskAsync(clientId), "Reading the gun names");

            return Require(await guns.SaveAsync(clientId, sheet, sheet.With(1, "Commander")), "Naming gun 1");
        });
        await WaitUntilAsync("gun 1's new name to be on its old score", StraightAway, () => Task.FromResult(HasChangedFrom(played)));
        using DesktopScreenshot named = await SeeCardAsync("The same score, straight after gun 1 was named Commander");
    });

    private static bool HasChangedFrom(DesktopScreenshot before)
    {
        using DesktopScreenshot now = Desktop.TakeScreenshot();

        return now.ShareDifferentFrom(before) > 0.0002;
    }

    private Task SaveGameAsync(Guid clientId, params PlayerScoreDTO[] scores) => Server.AsAdminAsync(async services =>
        Require(await services.GetRequiredService<IGameResultService>().RecordCompletedGameAsync(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = GameStatus.NotStarted,
            TotalTimeSeconds = 900,
            PlayerCount = scores.Length,
            PlayerScores = [.. scores]
        }), "Saving the game"));
}
