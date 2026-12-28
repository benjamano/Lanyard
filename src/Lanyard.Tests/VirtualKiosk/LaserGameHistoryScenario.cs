using System.Net;
using System.Text;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame.History;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// There's no laser tag system on this PC, so the game is one the kiosk recorded before it was started.
[TestClass]
[TestCategory(Category)]
public class LaserGameHistoryScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Keeps the laser games it recorded, and not a replay")]
    public Task KeepsGamesAndNotReplays() => RunAsync(async () =>
    {
        DateTime started = DateTime.UtcNow.AddHours(-1);
        RecordGame(started.AddDays(-20));
        RecordGame(started);

        // Replays the same game, so if replays were kept there'd be two.
        KioskProcess kiosk = StartKiosk(settings: new Dictionary<string, string>
        {
            ["LANYARD_CLIENT_REPLAY_FILE"] = LaserGameFiles.PathFor(KioskProfile.LaserGames, started),
            ["LANYARD_CLIENT_REPLAY_SPEED"] = "10"
        });
        Guid clientId = await PairAsync(kiosk);
        await kiosk.Output.WaitForAsync("Replaying ", TimeSpan.FromSeconds(60));
        await WaitUntilConnectedAsync(clientId);

        // The game is 20 seconds long, so 2 at that speed.
        await Task.Delay(TimeSpan.FromSeconds(10));

        LaserGameListDTO games = await AskAsync("Listing its laser games", x => x.GetRecordedLaserGamesAsync(clientId, new LaserGameSearchDTO(), "Virtual kiosk"));
        Assert.IsNull(games.Problem);
        Assert.HasCount(1, games.Games, "It should have the one game: not the replay, and not the one from 20 days ago.");
        Assert.AreEqual(4, games.Games[0].Packets);

        LaserPacketPageDTO packets = await AskAsync("Reading its laser game", x => x.GetLaserPacketsAsync(clientId, new LaserPacketSearchDTO { GameId = games.Games[0].Id, UnrecognisedOnly = true }, "Virtual kiosk"));
        Assert.AreEqual("9,xxx", Encoding.Latin1.GetString(packets.Packets.Single().Payload));
        Note("The game it recorded was still there and could be read, and the replay wasn't kept.");
    });

    private static void RecordGame(DateTime startedUtc)
    {
        // The kiosk deletes the old one itself, so this mustn't.
        TestClock clock = new(startedUtc);
        LaserGameRecorder recorder = new(KioskProfile.LaserGames, "1.0.57", NullLogger<LaserGameRecorder>.Instance, new LaserGameRecorderOptions { KeepDays = 100 }, clock);

        void Add(double seconds, string payload, bool inGame)
        {
            clock.UtcNow = startedUtc.AddSeconds(seconds);
            recorder.Add(clock.UtcNow, IPAddress.Loopback, IPAddress.Loopback, Encoding.Latin1.GetBytes(payload), inGame);
        }

        Add(0, "4,@015,0", inGame: true);
        Add(1, "1,7573,\"@004\",20,1", inGame: true);
        Add(10, "9,Zoe", inGame: true);
        Add(20, "4,@014,0", inGame: false);
        recorder.Complete(TimeSpan.FromSeconds(10));
    }

    private async Task<T> AskAsync<T>(string what, Func<IClientDiagnosticsService, Task<Result<T>>> ask) =>
        Require(await Server.AsAdminAsync(services => ask(services.GetRequiredService<IClientDiagnosticsService>())), what);
}
