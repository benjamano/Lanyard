using System.Text;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Shared.LaserGame;

/// <summary>The kiosk's real decode, dispatch and game state path, as moved into Lanyard.Shared.</summary>
[TestClass]
public class LaserPacketPipelineTests
{
    // Real Begeara 2 packets (see LaserPacketDecoderTests).
    private static readonly byte[] GameStart = Convert.FromHexString("342c403031352c30");                          // 4,@015,0
    private static readonly byte[] GameEnd = Convert.FromHexString("342c403031342c30");                            // 4,@014,0
    private static readonly byte[] Timing = Convert.FromHexString("312c373537332c2240303034222c3630302c31");      // 1,7573,"@004",600,1
    private static readonly byte[] PlayerScore = Convert.FromHexString("332c312c302c33302c312c33302c332c31302c30"); // 3,1,0,30,1,30,3,10,0
    private static readonly byte[] ShotConfirmed = Convert.FromHexString("352c31312c312c322c302c302c302c30");     // 5,11,1,2,0,0,0,0

    // What the box sends when staff change the mode or length on it: mode, minutes and sound set, padded with spaces.
    private static readonly byte[] TenMinuteFastTeam = Ascii("4,@004   @01610  @0172,0");
    private static readonly byte[] TenMinuteFastSolo = Ascii("4,@003   @01610  @0172,0");
    private static readonly byte[] BlankStatus = Ascii("4, ,0");

    private GameStateService _state = null!;
    private LaserPacketPipeline _pipeline = null!;

    private int _started;
    private int _ended;
    private int _changed;
    private readonly List<PlayerHitDTO> _hits = [];

    [TestInitialize]
    public void SetUp()
    {
        _started = 0;
        _ended = 0;
        _changed = 0;
        _hits.Clear();

        _state = new GameStateService();
        _pipeline = new LaserPacketPipeline(new LaserGameActions(NullLogger<LaserGameActions>.Instance, _state), _state, NullLogger<LaserPacketPipeline>.Instance);

        _state.GameStarted += () => _started++;
        _state.GameEnded += () => _ended++;
        _state.GameStateChanged += () => _changed++;
        _state.PlayerHit += hit => _hits.Add(hit);
    }

    private static byte[] Ascii(string text) => Encoding.Latin1.GetBytes(text);

    // The box says the time about every 5 seconds, and can take about 15 to say the first one. Until then
    // there's no time, so the last game's mustn't be sent as this one's.
    [TestMethod]
    [DataRow(true, DisplayName = "The last game's end was seen")]
    [DataRow(false, DisplayName = "The last game's end was missed")]
    public void ANewGame_HasNoTimeLeft_UntilTheBoxGivesOne(bool endSeen)
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, Timing);

        if (endSeen)
        {
            _pipeline.Process(LaserPacketSource.Live, GameEnd);
        }

        _pipeline.Process(LaserPacketSource.Live, Ascii("4,@016,0"));
        Assert.AreEqual(GameStatus.GetReady, _state.GetGameStatus());
        Assert.AreEqual(0, _state.GetCurrentStatus().TimeRemainingSeconds, "Getting ready.");

        _pipeline.Process(LaserPacketSource.Live, GameStart);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());
        Assert.AreEqual(0, _state.GetCurrentStatus().TimeRemainingSeconds, "Started.");

        _pipeline.Process(LaserPacketSource.Live, Timing);
        Assert.AreEqual(600, _state.GetCurrentStatus().TimeRemainingSeconds);
    }

    [TestMethod]
    public void AWholeGame_StartsScoresAndEnds()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());

        _pipeline.Process(LaserPacketSource.Live, Timing);
        Assert.AreEqual(TimeSpan.FromSeconds(600), _state.GetTimeRemaining());

        _pipeline.Process(LaserPacketSource.Live, PlayerScore);
        PlayerScoreDTO? score = _state.GetPlayersScore(1);
        Assert.IsNotNull(score);
        Assert.AreEqual(30, score.Score);
        Assert.AreEqual(10, score.Accuracy);
        Assert.AreEqual(Team.Red, score.Team);

        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        Assert.AreEqual(GameStatus.NotStarted, _state.GetGameStatus());
        Assert.AreEqual(1, _started);
        Assert.AreEqual(1, _ended);
        Assert.HasCount(1, _state.GetAllPlayerScores(), "Scores stay up after the game until the next one starts.");
    }

    [TestMethod]
    public void ARepeatedStatusPacket_DoesNotStartTheGameTwice()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, GameEnd);
        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        Assert.AreEqual(1, _started);
        Assert.AreEqual(1, _ended);
    }

    [TestMethod]
    [DataRow("4,@004   @01610  @0172,0", GameMode.FastTeam, 10)]
    [DataRow("4,@003   @01610  @0172,0", GameMode.FastSolo, 10)]
    [DataRow("4,@001   @01615  @0171,0", GameMode.StandardSolo, 15)]
    [DataRow("4,01615@01700@0012@0003", GameMode.FastSolo, 15)]
    public void ASettingsPacket_BeforeAGame_SetsTheModeAndLength_WithoutStartingOrEndingOne(string payload, GameMode mode, int minutes)
    {
        _pipeline.Process(LaserPacketSource.Live, Ascii(payload));

        LaserGameStatusDTO status = _state.GetCurrentStatus();
        Assert.AreEqual(mode, status.GameMode);
        Assert.AreEqual(minutes * 60, status.TotalTimeSeconds);
        Assert.AreEqual(GameStatus.NotStarted, status.Status);
        Assert.AreEqual(0, status.TimeRemainingSeconds);
        Assert.AreEqual(0, _started);
        Assert.AreEqual(0, _ended);
        Assert.AreEqual(1, _changed, "The mode and length reach the server together.");
    }

    [TestMethod]
    public void ChangingTheSettingsTwice_KeepsTheLast_AndTheGameThatFollowsHasThem()
    {
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastSolo);
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, GameStart);

        LaserGameStatusDTO started = _state.GetCurrentStatus();
        Assert.AreEqual(GameMode.FastTeam, started.GameMode, "Known from the start, about 15 seconds before the first countdown packet.");
        Assert.AreEqual(600, started.TotalTimeSeconds);
        Assert.AreEqual(1, _started);
    }

    [TestMethod]
    public void AGameWithNoSettingsChangeBeforeIt_KeepsTheModeAndLengthOfTheLast()
    {
        // The box only sends its settings when they change, so most games start without any.
        List<LaserGameStatusDTO> ends = [];
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);

        for (int game = 0; game < 2; game++)
        {
            _pipeline.Process(LaserPacketSource.Live, GameStart);
            _pipeline.Process(LaserPacketSource.Live, Timing);
            _pipeline.Process(LaserPacketSource.Live, BlankStatus);
            Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus(), "A blank status changes nothing.");
            Assert.AreEqual(600, _state.GetCurrentStatus().TotalTimeSeconds);
            _pipeline.Process(LaserPacketSource.Live, GameEnd);
            ends.Add(_state.GetCurrentStatus());
        }

        Assert.AreEqual(2, _started);
        Assert.AreEqual(2, _ended);
        Assert.IsTrue(ends.All(x => x is { TotalTimeSeconds: 600, TimeRemainingSeconds: 0, GameMode: GameMode.FastTeam }));
    }

    [TestMethod]
    public void ASettingsPacket_DuringAGame_WaitsForTheNextOne()
    {
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, Timing);

        _pipeline.Process(LaserPacketSource.Live, Ascii("4,@003   @01615  @0172,0"));

        LaserGameStatusDTO playing = _state.GetCurrentStatus();
        Assert.AreEqual(GameStatus.InGame, playing.Status);
        Assert.AreEqual(GameMode.FastTeam, playing.GameMode);
        Assert.AreEqual(600, playing.TotalTimeSeconds);

        List<LaserGameStatusDTO> sent = [];
        _state.GameStateChanged += () => sent.Add(_state.GetCurrentStatus());
        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        Assert.AreEqual(GameStatus.NotStarted, sent[0].Status);
        Assert.AreEqual(GameMode.FastTeam, sent[0].GameMode, "The finished game is saved from the first status after it.");
        Assert.AreEqual(600, sent[0].TotalTimeSeconds);
        Assert.AreEqual(GameMode.FastSolo, sent[^1].GameMode);
        Assert.AreEqual(900, sent[^1].TotalTimeSeconds);
        Assert.AreEqual(1, _started);
        Assert.AreEqual(1, _ended);
    }

    [TestMethod]
    public void TheBoxsSettings_ComeBackAfterAReplay_WithAnyChangeMadeDuringIt()
    {
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);

        _pipeline.SwitchSource(LaserPacketSource.Replay);
        Assert.IsNull(_state.GetGameMode(), "The replay doesn't start with the real box's mode.");
        _pipeline.Process(LaserPacketSource.Replay, Ascii("4,@002   @01620  @0171,0"));
        _pipeline.SwitchSource(LaserPacketSource.Live);
        Assert.AreEqual(GameMode.FastTeam, _state.GetGameMode());
        Assert.AreEqual(TimeSpan.FromMinutes(10), _state.GetGameLength());

        _pipeline.SwitchSource(LaserPacketSource.Replay);
        _pipeline.Process(LaserPacketSource.Live, Ascii("4,@003   @01615  @0172,0"));
        Assert.IsNull(_state.GetGameMode(), "A live change mustn't show in the replay.");
        _pipeline.SwitchSource(LaserPacketSource.Live);
        Assert.AreEqual(GameMode.FastSolo, _state.GetGameMode());
        Assert.AreEqual(TimeSpan.FromMinutes(15), _state.GetGameLength());
    }

    [TestMethod]
    public void ACountdownPacketRepeatedAfterTheEnd_LeavesTheNextGamesModeAlone()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, Timing);
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastSolo);
        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        _pipeline.Process(LaserPacketSource.Live, Ascii("1,7573,\"@004\",0,1"));

        Assert.AreEqual(GameMode.FastSolo, _state.GetGameMode());
        Assert.AreEqual(1, _ended);
    }

    [TestMethod]
    public void SettingsChangedDuringAGame_AreUsedForTheNext_WhenItsEndIsMissed()
    {
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastSolo);

        _pipeline.Process(LaserPacketSource.Live, Ascii("4,@016,0")); // get ready
        Assert.AreEqual(GameMode.FastSolo, _state.GetGameMode());

        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, GameEnd);
        Assert.AreEqual(GameMode.FastTeam, _state.GetGameMode(), "The older change mustn't come back.");
    }

    [TestMethod]
    [DataRow("4, ,0", false)]
    [DataRow("4,,0", true)]
    [DataRow("4,@01x,0", true)]
    public void ABlankStatus_IsNotWarnedAbout_ButOneThatCantBeReadIs(string payload, bool warns)
    {
        Mock<ILogger<LaserGameActions>> logger = new();
        LaserPacketPipeline pipeline = new(new LaserGameActions(logger.Object, _state), _state, NullLogger<LaserPacketPipeline>.Instance);

        pipeline.Process(LaserPacketSource.Live, Ascii(payload));

        Assert.AreEqual(warns, logger.Invocations.Any(x => x.Method.Name == nameof(ILogger.Log) && x.Arguments[0].Equals(LogLevel.Warning)));
        Assert.AreEqual(0, _changed);
    }

    [TestMethod]
    public void TheLastGamesScores_KeepTheModeTheyWerePlayedIn_WhenTheBoxIsSetToAnother()
    {
        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastTeam);
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, PlayerScore);
        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        _pipeline.Process(LaserPacketSource.Live, TenMinuteFastSolo);

        LaserGameStatusDTO between = _state.GetCurrentStatus();
        Assert.AreEqual(GameMode.FastSolo, between.GameMode);
        Assert.AreEqual(GameMode.FastTeam, between.ModeOfScores());

        _pipeline.Process(LaserPacketSource.Live, GameStart);
        Assert.AreEqual(GameMode.FastSolo, _state.GetCurrentStatus().ModeOfScores());
    }

    [TestMethod]
    public void ShotConfirmed_RaisesPlayerHit()
    {
        _pipeline.Process(LaserPacketSource.Live, ShotConfirmed);

        Assert.HasCount(1, _hits);
        Assert.AreEqual(11, _hits[0].ShotGunId);
        Assert.AreEqual(1, _hits[0].ShotByGunId);
    }

    [TestMethod]
    [DataRow("4,Zoë Smith,0")]
    [DataRow("3,Smith,0,30,1,30,3,10,0")]
    [DataRow("5,1,Smith,0")]
    [DataRow("1,1,\"@004\",Smith,1")]
    public void TextWhereANumberShouldBe_IsHiddenInTheLog(string payload)
    {
        Mock<ILogger<LaserGameActions>> logger = new();
        LaserPacketPipeline pipeline = new(new LaserGameActions(logger.Object, _state), _state, NullLogger<LaserPacketPipeline>.Instance);

        pipeline.Process(LaserPacketSource.Live, Ascii(payload));

        string logged = string.Join('\n', logger.Invocations.Where(x => x.Method.Name == nameof(ILogger.Log)).Select(x => x.Arguments[2].ToString()));
        StringAssert.Contains(logged, "xxxxx");
        Assert.IsFalse(logged.Contains("Smith"), logged);
    }

    [TestMethod]
    public void ShortGarbledAndTeamScorePackets_ChangeNothing()
    {
        _pipeline.Process(LaserPacketSource.Live, Ascii("3,1,0"));          // a score packet with too few fields
        _pipeline.Process(LaserPacketSource.Live, Ascii("x,1,2,3"));        // not a packet type
        _pipeline.Process(LaserPacketSource.Live, Ascii("2,0,120,1"));      // team score, worked out from player scores instead
        _pipeline.Process(LaserPacketSource.Live, ReadOnlySpan<byte>.Empty);
        _pipeline.Dispatch(LaserPacketSource.Live, []);

        Assert.AreEqual(0, _changed);
        Assert.IsEmpty(_state.GetAllPlayerScores());
    }

    [TestMethod]
    public void Dispatch_TakesDecodedFields_LikeProcess()
    {
        _pipeline.Dispatch(LaserPacketSource.Live, ["4", "@015", "0"]);

        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());
    }

    [TestMethod]
    public void PacketsFromManyThreads_AreAllApplied()
    {
        // Every packet takes the pipeline's lock, so concurrent callers can't corrupt the score list.
        Parallel.For(1, 201, gun => _pipeline.Process(LaserPacketSource.Live, Ascii($"3,{gun},0,{gun * 10},1,30,3,50,0")));

        List<PlayerScoreDTO> scores = _state.GetAllPlayerScores();

        Assert.HasCount(200, scores);
        Assert.AreEqual(1000, scores.Single(s => s.GunId == 100).Score);
    }

    [TestMethod]
    public void Reset_DropsTheGameWithoutEndingIt()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, Timing);
        _pipeline.Process(LaserPacketSource.Live, PlayerScore);
        int changedBefore = _changed;

        _state.Reset(LaserPacketSource.Replay);

        Assert.AreEqual(GameStatus.NotStarted, _state.GetGameStatus());
        Assert.AreEqual(TimeSpan.Zero, _state.GetTimeRemaining());
        Assert.IsEmpty(_state.GetAllPlayerScores());
        Assert.AreEqual(LaserPacketSource.Replay, _state.Source);
        Assert.AreEqual(0, _ended, "A reset isn't a finished game, so nothing may record it as one.");
        Assert.AreEqual(changedBefore + 1, _changed);
    }

    [TestMethod]
    public void Source_StartsLive()
    {
        Assert.AreEqual(LaserPacketSource.Live, _state.Source);
    }

    [TestMethod]
    public async Task ARecording_ReplaysToTheSameGameAsTheLivePackets()
    {
        byte[][] game = [GameStart, Timing, PlayerScore, ShotConfirmed, GameEnd];

        foreach (byte[] packet in game)
        {
            _pipeline.Process(LaserPacketSource.Live, packet);
        }

        LaserGameStatusDTO live = _state.GetCurrentStatus();

        using MemoryStream file = new();

        await using (LaserCaptureWriter writer = new(file, leaveOpen: true))
        {
            await writer.WriteHeaderAsync(new LaserCaptureHeader { RecordedAtUtc = DateTime.UtcNow }, CancellationToken.None);

            for (int i = 0; i < game.Length; i++)
            {
                await writer.WritePacketAsync(new LaserCapturePacket(i * 1000L, "192.168.0.10", "192.168.0.255", game[i]), CancellationToken.None);
            }
        }

        file.Position = 0;
        LaserCapture capture = await LaserCaptureReader.ReadAsync(file, CancellationToken.None);

        SetUp();

        foreach (LaserCapturePacket packet in capture.Packets)
        {
            _pipeline.Process(LaserPacketSource.Live, packet.Payload);
        }

        LaserGameStatusDTO replayed = _state.GetCurrentStatus();

        Assert.AreEqual(live.Status, replayed.Status);
        Assert.AreEqual(live.PlayerCount, replayed.PlayerCount);
        Assert.AreEqual(live.PlayerScores.Single().Score, replayed.PlayerScores.Single().Score);
        Assert.AreEqual(1, _started);
        Assert.AreEqual(1, _ended);
    }

    [TestMethod]
    public void SwitchSource_ToReplay_IsRefusedDuringALiveGame()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);

        Assert.IsFalse(_pipeline.SwitchSource(LaserPacketSource.Replay));
        Assert.AreEqual(LaserPacketSource.Live, _state.Source);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus(), "A refused switch must leave the real game alone.");
    }

    [TestMethod]
    public void SwitchSource_ToReplay_WorksWhenIdle_AndMarksTheStatusAsAReplay()
    {
        _pipeline.Process(LaserPacketSource.Live, PlayerScore);

        Assert.IsTrue(_pipeline.SwitchSource(LaserPacketSource.Replay));

        LaserGameStatusDTO status = _state.GetCurrentStatus();
        Assert.IsTrue(status.IsReplay);
        Assert.AreEqual(0, status.PlayerCount, "The last live game's scores are dropped.");
    }

    [TestMethod]
    public void SwitchSource_BackToLive_IsAllowedMidReplayGame()
    {
        _pipeline.SwitchSource(LaserPacketSource.Replay);
        _pipeline.Process(LaserPacketSource.Replay, GameStart);

        Assert.IsTrue(_pipeline.SwitchSource(LaserPacketSource.Live));
        Assert.AreEqual(GameStatus.NotStarted, _state.GetGameStatus());
        Assert.IsFalse(_state.GetCurrentStatus().IsReplay);
        Assert.AreEqual(0, _ended, "Abandoning a replayed game isn't a game ending.");
    }

    [TestMethod]
    public void ReplayPackets_AreDropped_WhileFollowingLive()
    {
        _pipeline.Process(LaserPacketSource.Replay, GameStart);

        Assert.AreEqual(GameStatus.NotStarted, _state.GetGameStatus());
        Assert.AreEqual(0, _started);
    }

    [TestMethod]
    public void IdleLivePackets_AreIgnoredAndCounted_DuringAReplay()
    {
        _pipeline.SwitchSource(LaserPacketSource.Replay);
        _pipeline.Process(LaserPacketSource.Replay, GameStart);
        _pipeline.Process(LaserPacketSource.Replay, PlayerScore);

        _pipeline.Process(LaserPacketSource.Live, Ascii("3,7,2,500,1,30,3,90,0"));
        _pipeline.Process(LaserPacketSource.Live, GameEnd);

        Assert.AreEqual(2, _pipeline.IgnoredLivePackets);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus(), "A live game end mustn't end the replayed game.");
        Assert.IsNull(_state.GetPlayersScore(7), "Live scores mustn't leak into the replay.");
        Assert.AreEqual(LaserPacketSource.Replay, _state.Source);
    }

    [TestMethod]
    public void ALiveGameStart_TakesOverFromAReplay()
    {
        int tookOver = 0;
        _pipeline.LiveGameTookOver += () => tookOver++;

        _pipeline.SwitchSource(LaserPacketSource.Replay);
        _pipeline.Process(LaserPacketSource.Replay, GameStart);
        _pipeline.Process(LaserPacketSource.Replay, PlayerScore);
        _started = 0;

        _pipeline.Process(LaserPacketSource.Live, GameStart);

        Assert.AreEqual(1, tookOver);
        Assert.AreEqual(LaserPacketSource.Live, _state.Source);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());
        Assert.AreEqual(1, _started, "The live game starts from scratch.");
        Assert.IsEmpty(_state.GetAllPlayerScores(), "The replay's scores are gone.");
        Assert.IsFalse(_state.GetCurrentStatus().IsReplay);
        Assert.AreEqual(0, _ended);

        // A replay packet still in flight after the takeover is dropped.
        _pipeline.Process(LaserPacketSource.Replay, GameEnd);
        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());
    }

    [TestMethod]
    public void ALiveCountdown_AlsoTakesOverFromAReplay()
    {
        _pipeline.SwitchSource(LaserPacketSource.Replay);

        _pipeline.Process(LaserPacketSource.Live, Timing);

        Assert.AreEqual(LaserPacketSource.Live, _state.Source);
        Assert.AreEqual(TimeSpan.FromSeconds(600), _state.GetTimeRemaining());
    }

    [TestMethod]
    public void SwitchSource_ToLive_WhenAlreadyLive_LeavesARealGameAlone()
    {
        _pipeline.Process(LaserPacketSource.Live, GameStart);
        _pipeline.Process(LaserPacketSource.Live, PlayerScore);
        int changed = _changed;

        Assert.IsTrue(_pipeline.SwitchSource(LaserPacketSource.Live));

        Assert.AreEqual(GameStatus.InGame, _state.GetGameStatus());
        Assert.HasCount(1, _state.GetAllPlayerScores());
        Assert.AreEqual(changed, _changed, "Nothing was reset.");
    }

    [TestMethod]
    public void StartsAGame_MatchesWhatTheActionsTreatAsAStart()
    {
        Assert.IsTrue(LaserPacketPipeline.StartsAGame(["4", "@015", "0"]));     // InGame
        Assert.IsTrue(LaserPacketPipeline.StartsAGame(["4", "@016", "0"]));     // GetReady
        Assert.IsTrue(LaserPacketPipeline.StartsAGame(["1", "7573", "\"@004\"", "600", "1"]));

        Assert.IsFalse(LaserPacketPipeline.StartsAGame(["4", "@014", "0"]));    // NotStarted
        Assert.IsFalse(LaserPacketPipeline.StartsAGame(["1", "7573", "\"@004\"", "0", "1"]));
        Assert.IsFalse(LaserPacketPipeline.StartsAGame(["4", "@004   @01610  @0172", "0"])); // a settings packet
        Assert.IsFalse(LaserPacketPipeline.StartsAGame(["3", "1", "0", "30", "1", "30", "3", "10", "0"]));
        Assert.IsFalse(LaserPacketPipeline.StartsAGame(["1", "7573"]));
        Assert.IsFalse(LaserPacketPipeline.StartsAGame([]));
    }
}
