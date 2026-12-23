using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.LaserGame;

/// <summary>
/// Replays the recordings in Fixtures/ through the kiosk's real decode, dispatch and game state
/// code. Every recording must read, play to the end and hold as many whole games as its footer
/// says; the sample game is checked score by score. A real game recorded at the venue becomes a
/// test by dropping its .lanyardcap file into the folder.
/// </summary>
[TestClass]
public class LaserReplayFixtureTests
{
    private static string FixtureDirectory => Path.Combine(AppContext.BaseDirectory, "Shared", "LaserGame", "Fixtures");

    public static IEnumerable<object[]> Fixtures()
        => Directory.GetFiles(FixtureDirectory, "*" + LaserCaptureFormat.FileExtension)
            .Order()
            .Select(path => new object[] { Path.GetFileName(path) });

    private sealed record Replayed(GameStateService State, List<GameStatus> Edges, int Starts, int Ends, LaserGameStatusDTO StatusAtEnd);

    private static async Task<(LaserCapture Capture, Replayed Result)> ReplayAsync(string fileName)
    {
        LaserCapture capture;

        await using (FileStream file = File.OpenRead(Path.Combine(FixtureDirectory, fileName)))
        {
            capture = await LaserCaptureReader.ReadAsync(file, CancellationToken.None);
        }

        GameStateService state = new();
        LaserPacketPipeline pipeline = new(new LaserGameActions(NullLogger<LaserGameActions>.Instance, state), state, NullLogger<LaserPacketPipeline>.Instance);

        // Switches to the replay first: that reset isn't part of the recording.
        LaserReplayRunner runner = new(pipeline);
        Assert.IsTrue(runner.TryBegin());

        List<GameStatus> edges = [];
        int starts = 0;
        int ends = 0;
        LaserGameStatusDTO? statusAtEnd = null;

        state.GameStateChanged += () =>
        {
            GameStatus now = state.GetGameStatus();

            if (edges.Count == 0 || edges[^1] != now)
            {
                edges.Add(now);
            }
        };
        state.GameStarted += () => starts++;

        // The publish the server records a game from is taken at this moment (see HandleGameEnded).
        state.GameEnded += () => ends++;
        state.GameStateChanged += () =>
        {
            if (state.GetGameStatus() == GameStatus.NotStarted && ends > 0 && statusAtEnd == null)
            {
                statusAtEnd = state.GetCurrentStatus();
            }
        };

        LaserReplayOutcome outcome = await runner.PlayAsync(capture, LaserReplayRunner.Instant, null, CancellationToken.None);

        Assert.AreEqual(LaserReplayEnd.Completed, outcome.End);
        Assert.AreEqual(capture.Packets.Count, outcome.PacketsPlayed);

        return (capture, new Replayed(state, edges, starts, ends, statusAtEnd ?? state.GetCurrentStatus()));
    }

    [TestMethod]
    public void ThereIsAtLeastOneFixture()
    {
        Assert.IsNotEmpty(Fixtures().ToList(), $"No recordings found in {FixtureDirectory}.");
    }

    [TestMethod]
    [DynamicData(nameof(Fixtures))]
    public async Task EveryRecording_ReplaysToTheGamesItsFooterCounts(string fileName)
    {
        (LaserCapture capture, Replayed replayed) = await ReplayAsync(fileName);

        Assert.IsNotNull(capture.Footer, $"{fileName} has no footer, so it was cut off while recording.");
        Assert.IsFalse(capture.Truncated);
        Assert.AreEqual(capture.Footer.Packets, capture.Packets.Count);
        Assert.AreEqual(capture.Footer.Games, replayed.Ends, $"{fileName} should replay to {capture.Footer.Games} finished game(s).");
        Assert.IsTrue(replayed.State.GetCurrentStatus().IsReplay, "Everything a replay publishes is marked as a replay.");
    }

    [TestMethod]
    public async Task TheSampleGame_ReplaysScoreByScore()
    {
        (_, Replayed replayed) = await ReplayAsync("sample-two-player-game.lanyardcap");

        CollectionAssert.AreEqual(new[] { GameStatus.GetReady, GameStatus.InGame, GameStatus.NotStarted }, replayed.Edges);
        Assert.AreEqual(1, replayed.Starts);
        Assert.AreEqual(1, replayed.Ends);

        // At the end edge the server reads the final scores: gun 1 (red) on 60, gun 2 (green) on 45.
        List<PlayerScoreDTO> atEnd = replayed.StatusAtEnd.PlayerScores.OrderBy(x => x.GunId).ToList();
        Assert.HasCount(2, atEnd);
        Assert.AreEqual(60, atEnd[0].Score);
        Assert.AreEqual(Team.Red, atEnd[0].Team);
        Assert.AreEqual(25, atEnd[0].Accuracy);
        Assert.AreEqual(45, atEnd[1].Score);
        Assert.AreEqual(Team.Green, atEnd[1].Team);
        Assert.IsTrue(replayed.StatusAtEnd.IsReplay);

        // The score packet the box sends just after the end still updates the board.
        Assert.AreEqual(50, replayed.State.GetPlayersScore(2)?.Score);
    }
}
