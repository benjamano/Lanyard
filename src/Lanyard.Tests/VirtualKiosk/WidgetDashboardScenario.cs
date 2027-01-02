using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NAudio.Wave;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A staff kiosk's dashboard: a clock, and a button that starts a show on the same screen. The button's
// white tile covers most of the screen, and without its stylesheet it would be Windows' button grey.
[TestClass]
[TestCategory(Category)]
public class WidgetDashboardScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Starts a show from a button on a dashboard")]
    public Task Button() => PressAsync(afterNewServer: false);

    // The page keeps the token its window was opened with, and the new server has to take it.
    [TestMethod(DisplayName = "New server released: a button on a dashboard still starts its show")]
    public Task ButtonAfterANewServer() => PressAsync(afterNewServer: true);

    private Task PressAsync(bool afterNewServer) => RunAsync(async () =>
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

        if (afterNewServer)
        {
            await ReleaseNewServerAsync(away: TimeSpan.FromSeconds(15));
            await WaitUntilConnectedAsync(clientId);
            await WaitUntilAsync("the dashboard to be on the new server", TimeSpan.FromSeconds(60),
                () => Task.FromResult(Server.Services.GetRequiredService<IProjectionProgramRunnerService>().GetRunningState(clientId, 0) is not null));
            await WaitUntilAsync("the dashboard to be drawn again", TimeSpan.FromSeconds(60), () => Task.FromResult(IsShowingTheWidgets()));
        }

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
    public Task LaserGameCountdown() => RunAsync(async () =>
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

        // Scores repeat the last time the box gave, and mustn't put the clock back up to it.
        await PublishAsync(clientId, GameStatus.InGame, left: 90, total: 100);
        await Task.Delay(TimeSpan.FromSeconds(1));
        double before = TimeLeftLine();

        for (int score = 0; score < 15; score++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            await PublishAsync(clientId, GameStatus.InGame, left: 90, total: 100);
        }

        await Task.Delay(TimeSpan.FromSeconds(0.5));
        double after = TimeLeftLine();
        Assert.IsLessThan(before * 0.92, after, "15 seconds of scores should have left the line about a sixth shorter.");

        await PublishAsync(clientId, GameStatus.NotStarted);
        await WaitUntilAsync("the countdown to go when the game ends", TimeSpan.FromSeconds(30), () => Task.FromResult(!IsCountingDown()));

        // The next game has started, but the box hasn't said the time yet: no 0:00 over an empty line.
        double without = EmptyLine();
        await PublishAsync(clientId, GameStatus.InGame, left: 0);
        await Task.Delay(TimeSpan.FromSeconds(2));

        using (DesktopScreenshot started = Desktop.TakeScreenshot())
        {
            KeepPicture(started, "The next game, before the box says the time");
        }

        Assert.IsLessThan(without + 0.001, EmptyLine(), "The line for the time left was drawn before there was a time.");
    });

    // Nobody is signed in on this screen, so the press has to be taken from the kiosk itself. A scene that is
    // on has a green edge and icon, and nothing else on the screen is green.
    [TestMethod(DisplayName = "Turns a lighting scene on and off from a dashboard")]
    public Task LightingScene() => LightingSceneAsync(fromAButton: false);

    [TestMethod(DisplayName = "Turns a lighting scene on and off from a button on a dashboard")]
    public Task LightingSceneButton() => LightingSceneAsync(fromAButton: true);

    private Task LightingSceneAsync(bool fromAButton) => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        DmxScene scene = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = await KioskTestSupport.GetSeedCompanyIdAsync(Server),
            ClientId = clientId,
            Name = "House lights",
            Loop = true,
            CreateByUserId = "virtual-kiosk",
            Steps = [new DmxSceneStep
            {
                Id = Guid.NewGuid(), Name = "Step 1", StepNumber = 1, Duration = TimeSpan.FromSeconds(1), CreateByUserId = "virtual-kiosk",
                ChannelValues = [new DmxSceneStepChannelValue { Id = Guid.NewGuid(), ChannelNumber = 1, Value = 200, CreateByUserId = "virtual-kiosk" }]
            }]
        };

        await using (ApplicationDbContext db = await Server.OpenDatabaseAsync())
        {
            db.Add(scene);
            await db.SaveChangesAsync();
        }

        DashboardWidget widget = fromAButton
            ? new ButtonWidget { Label = scene.Name, ActionType = ButtonActionType.RunLightingScene, ClientId = clientId, DmxSceneId = scene.Id }
            : new LightingScenesWidget { ClientId = clientId, SceneIds = scene.Id.ToString(), Columns = 1 };
        (widget.GridW, widget.GridH, widget.KioskAudience, widget.UsableSignedOut) = (12, 6, KioskWidgetAudience.Always, true);
        await ShowDashboardAsync(clientId, widget);

        await WaitUntilAsync("the dashboard, with nothing in front of it", TimeSpan.FromSeconds(60), () => Task.FromResult(IsShowingTheWidgets()));
        await Task.Delay(TimeSpan.FromSeconds(8));
        Assert.IsFalse(IsSceneOn(), "The scene was shown as on before it was pressed.");

        IDmxSceneRunnerService runner = Server.Services.GetRequiredService<IDmxSceneRunnerService>();

        foreach (bool on in new[] { true, false })
        {
            using (DesktopScreenshot before = Desktop.TakeScreenshot())
            {
                Desktop.Click(before.Width / 2, 90);
            }

            await WaitUntilAsync(on ? "the scene to run" : "the scene to stop", TimeSpan.FromSeconds(20), () => Task.FromResult(runner.GetRunningSceneIds(clientId).Contains(scene.Id) == on));
            await WaitUntilAsync(on ? "its tile to say so" : "its tile to go back", TimeSpan.FromSeconds(20), () => Task.FromResult(IsSceneOn() == on));

            using DesktopScreenshot after = Desktop.TakeScreenshot();
            KeepPicture(after, on ? "The lighting scene, on" : "The lighting scene, off again");
        }
    });

    private static bool IsSceneOn() => ShareOfScreen("#13804b") > 0.0005;

    // Notes over the top half and the music under it. Pressed with the mouse only: the button that adds a
    // line to the notes, 193 across and 18 down its tile, then pause, 81 across and just above the middle.
    [TestMethod(DisplayName = "Saves notes and pauses the music from a dashboard")]
    public Task NotesAndMusic() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        TextAreaWidget notes = new() { Id = Guid.NewGuid(), GridX = 0, GridY = 0, GridW = 12, GridH = 3, Content = "<p>Ghost is away for repair</p>", EditableOnKiosk = true, KioskAutoSave = true };

        await ShowDashboardAsync(clientId, notes, new MusicTimelineWidget { ClientId = clientId, GridX = 0, GridY = 3, GridW = 12, GridH = 3 });
        await PlayAsync(clientId, TimeSpan.FromMinutes(2), TestSongs.LowTone, TestSongs.HighTone);
        await WaitUntilAsync("the dashboard, with nothing in front of it", TimeSpan.FromSeconds(60), () => Task.FromResult(IsShowingTheWidgets()));
        await Task.Delay(TimeSpan.FromSeconds(8));

        Desktop.Click(201, 26);
        await WaitUntilAsync("the notes to be saved with the line in them", TimeSpan.FromSeconds(20), async () =>
        {
            await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
            string? saved = (await db.Set<DashboardWidget>().OfType<TextAreaWidget>().AsNoTracking().SingleAsync(x => x.Id == notes.Id)).Content;

            return saved?.Contains("<hr") == true && saved.Contains("Ghost is away for repair");
        });

        IMusicPlayerService music = Server.Services.GetRequiredService<IMusicPlayerService>();
        await WaitUntilAsync("the music to be playing", TimeSpan.FromSeconds(20), () => Task.FromResult(music.GetSnapshot(clientId).State == PlaybackState.Playing));
        Desktop.Click(89, 789);
        await WaitUntilAsync("the kiosk to say the music is paused", TimeSpan.FromSeconds(20), () => Task.FromResult(music.GetSnapshot(clientId).State == PlaybackState.Paused));

        using DesktopScreenshot after = Desktop.TakeScreenshot();
        KeepPicture(after, "The notes saved, and the music paused");
    });

    private Task PublishAsync(Guid clientId, GameStatus status, int left = 880, int total = 900) => Server.AsAdminAsync(async services =>
    {
        await services.GetRequiredService<ILaserGameStatusIngestService>().IngestAsync(clientId, new LaserGameStatusDTO
        {
            ClientId = clientId,
            Status = status,
            TotalTimeSeconds = total,
            TimeRemainingSeconds = status == GameStatus.InGame ? left : 0
        });

        return true;
    });

    internal static bool IsCountingDown() => TimeLeftLine() > 0.002;

    // How much of the screen the line takes up, which shrinks with the time left.
    private static double TimeLeftLine() => ShareOfScreen("#4a4a52");

    // The part of the line behind it, for the time that has gone.
    private static double EmptyLine() => ShareOfScreen("#d2d2d7");

    private static double ShareOfScreen(string colour)
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(SKColor.Parse(colour));
    }

    // White tiles with something on them. Before the page has loaded it is all one colour.
    internal static bool IsShowingTheWidgets()
    {
        using DesktopScreenshot screen = Desktop.TakeScreenshot();

        return screen.ShareOf(SKColors.White) is > 0.6 and < 0.998 && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null;
    }
}
