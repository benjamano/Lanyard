using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A staff kiosk's dashboard: a clock, and a button that starts a show on the same screen. The button's
// white tile covers most of the screen, and without its stylesheet it would be Windows' button grey.
[TestClass]
[TestCategory(Category)]
public class WidgetDashboardScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Starts a show from a button on a dashboard")]
    public Task Button() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid showId = await SaveShowAsync(new TestScene(SKColors.Teal, "Briefing", TimeSpan.FromMinutes(5)));

        await ShowDashboardAsync(clientId,
            new ButtonWidget
            {
                GridX = 0,
                GridY = 0,
                GridW = 12,
                GridH = 4,
                Label = "Play Briefing",
                ActionType = ButtonActionType.TriggerProjectionProgram,
                ClientId = clientId,
                ProjectionProgramId = showId,
                DisplayIndex = 0
            },
            new DigitalClockWidget { GridX = 0, GridY = 4, GridW = 12, GridH = 2, Is24HourFormat = true });

        await WaitUntilAsync("the dashboard, with nothing in front of it", TimeSpan.FromSeconds(60), () => Task.FromResult(IsShowingTheWidgets()));

        // The page is drawn before it can be pressed.
        await Task.Delay(TimeSpan.FromSeconds(5));

        using DesktopScreenshot dashboard = Desktop.TakeScreenshot();
        KeepPicture(dashboard, "The button and the clock");

        Desktop.Click(dashboard.Width / 2, dashboard.Height / 3);
        await SeeAsync(SKColors.Teal, "The show, after pressing the button");
    });

    // The time left is a line across the tile in a grey nothing else that wide is drawn in. The game
    // is said again each time round, as the kiosk says there's none on while it connects.
    [TestMethod(DisplayName = "Counts down a laser game on a dashboard")]
    public Task LaserGame() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        await ShowDashboardAsync(clientId, new ClientZoneLaserGameStatusWidget { ClientId = clientId, ShowTimeLeft = true, ShowGameHistory = true, GridW = 12, GridH = 6 });

        await WaitUntilAsync("the dashboard, with nothing in front of it", TimeSpan.FromSeconds(60), () => Task.FromResult(IsShowingTheWidgets()));
        Assert.IsFalse(IsCountingDown(), "It was counting down before a game started.");

        await WaitUntilAsync("the time left in the game", TimeSpan.FromSeconds(60), async () =>
        {
            await PublishAsync(clientId, GameStatus.InGame);
            await Task.Delay(TimeSpan.FromSeconds(1));

            return IsCountingDown();
        });

        using (DesktopScreenshot game = Desktop.TakeScreenshot())
        {
            KeepPicture(game, "The time left in the game");
        }

        await PublishAsync(clientId, GameStatus.NotStarted);
        await WaitUntilAsync("the countdown to go when the game ends", TimeSpan.FromSeconds(30), () => Task.FromResult(!IsCountingDown()));
    });

    private Task PublishAsync(Guid clientId, GameStatus status) => Server.AsAdminAsync(async services =>
    {
        await services.GetRequiredService<ILaserGameStatusIngestService>().IngestAsync(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = status,
            TotalTimeSeconds = 900,
            TimeRemainingSeconds = status == GameStatus.InGame ? 880 : 0
        });

        return true;
    });

    private static bool IsCountingDown()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(SKColor.Parse("#4a4a52")) > 0.002;
    }

    // White tiles with something on them. Before the page has loaded it is all one colour.
    private static bool IsShowingTheWidgets()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(SKColors.White) is > 0.6 and < 0.998 && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null;
    }
}
