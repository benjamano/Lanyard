using System.Net;
using System.Text;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.History;
using Lanyard.Shared.LaserGame.Pipeline;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.LaserGame;

[TestClass]
public class LaserGameRecorderTests
{
    private const string Start = "4,@015,0";
    private const string End = "4,@014,0";
    private const string Timing = "1,7573,\"@004\",600,1";
    private const string Score = "3,1,0,30,1,30,3,10,0";

    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress Box = IPAddress.Parse("192.168.0.10");

    // The clock jumps minutes between packets here, which mustn't look like silence.
    private static readonly LaserGameRecorderOptions Patient = new() { Silence = TimeSpan.FromDays(1) };

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"laser-games-{Guid.NewGuid():N}");
    private readonly TestClock _clock = new(Now);
    private readonly GameStateService _state = new();
    private LaserPacketPipeline _pipeline = null!;
    private LaserCaptureRecorder? _byHand;
    private TimeSpan _captureClockOffBy;

    [TestInitialize]
    public void SetUp() =>
        _pipeline = new LaserPacketPipeline(new LaserGameActions(NullLogger<LaserGameActions>.Instance, _state), _state, NullLogger<LaserPacketPipeline>.Instance);

    [TestCleanup]
    public void CleanUp()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private LaserGameRecorder NewRecorder(LaserGameRecorderOptions? options = null, Func<long?>? freeBytes = null, Action<string>? prepare = null) =>
        new(_folder, "1.0.57", NullLogger<LaserGameRecorder>.Instance, options ?? Patient, _clock, freeBytes ?? (() => null), prepare);

    // What PacketSniffer does with each packet off the network.
    private void Live(LaserGameRecorder recorder, double seconds, string payload)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(payload);
        _clock.UtcNow = Now.AddSeconds(seconds);
        DateTime at = _clock.UtcNow + _captureClockOffBy;

        _byHand?.TryRecord(at, Box, Box, bytes);
        _pipeline.Process(LaserPacketSource.Live, bytes);
        recorder.Add(at, Box, Box, bytes, _state.Source == LaserPacketSource.Live && _state.GetGameStatus() == GameStatus.InGame);
    }

    private void Replay(string payload) => _pipeline.Process(LaserPacketSource.Replay, Encoding.Latin1.GetBytes(payload));

    private static void Close(LaserGameRecorder recorder) => recorder.Complete(TimeSpan.FromSeconds(10));

    private List<RecordedLaserGameDTO> Games() => LaserGameHistoryReader.List(_folder, new()).Games;

    private async Task<LaserPacketPageDTO> PacketsAsync(string gameId, LaserPacketSearchDTO? search = null)
    {
        search ??= new();
        search.GameId = gameId;

        return (await LaserGameHistoryReader.ReadPacketsAsync(_folder, search, CancellationToken.None))!;
    }

    private static string[] Texts(LaserPacketPageDTO page) => [.. page.Packets.Select(x => Encoding.Latin1.GetString(x.Payload))];

    [TestMethod]
    public async Task AGame_IsKept_WithALittleFromBeforeAndAfter()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, -60, "9,long before");
        Live(recorder, -10, "4,16,0");
        Live(recorder, 0, Start);
        Live(recorder, 1, Timing);
        Live(recorder, 600, End);
        Live(recorder, 603, Score);
        Live(recorder, 620, "9,long after");
        Close(recorder);

        RecordedLaserGameDTO game = Games().Single();
        Assert.AreEqual("20261228-120000", game.Id);
        Assert.AreEqual(Now, game.StartedUtc);
        Assert.AreEqual(Now.AddSeconds(600), game.EndedUtc);
        Assert.AreEqual(5, game.Packets);
        Assert.AreEqual(0, game.Unrecognised);

        LaserPacketPageDTO page = await PacketsAsync(game.Id);
        CollectionAssert.AreEqual(new[] { "4,16,0", Start, Timing, End, Score }, Texts(page));
        CollectionAssert.AreEqual(new long[] { -10_000, 0, 1000, 600_000, 603_000 }, page.Packets.Select(x => x.OffsetMs).ToArray());
        Assert.IsNull(page.After);
    }

    [TestMethod]
    [DataRow(-3600)]
    [DataRow(3600)]
    public async Task ACaptureClockThatHasDrifted_ChangesNothing(int seconds)
    {
        _captureClockOffBy = TimeSpan.FromSeconds(seconds);
        LaserGameRecorder recorder = NewRecorder(Patient with { TickEvery = TimeSpan.FromMilliseconds(10) });
        Live(recorder, -10, "4,16,0");
        Live(recorder, 0, Start);
        Live(recorder, 600, End);
        await Task.Delay(100);
        Live(recorder, 603, Score);
        Close(recorder);

        RecordedLaserGameDTO game = Games().Single();
        Assert.AreEqual(Now, game.StartedUtc);
        Assert.AreEqual(Now.AddSeconds(600), game.EndedUtc);
        CollectionAssert.AreEqual(new long[] { -10_000, 0, 600_000, 603_000 }, (await PacketsAsync(game.Id)).Packets.Select(x => x.OffsetMs).ToArray());
    }

    [TestMethod]
    public void TwoGamesInARow_AreTwoRecordings()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Live(recorder, 600, End);
        Live(recorder, 602, Start);
        Live(recorder, 1200, End);
        Close(recorder);

        CollectionAssert.AreEqual(new[] { "20261228-121002", "20261228-120000" }, Games().Select(x => x.Id).ToArray());
        Assert.IsTrue(Games().All(x => x.EndedUtc != null));
    }

    [TestMethod]
    public async Task AGameDuringAManualRecording_IsKeptOnceInEach()
    {
        using MemoryStream file = new();
        await using LaserCaptureRecorder byHand = new(file, new LaserCaptureHeader { RecordedAtUtc = Now }, new() { Mode = LaserCaptureStopMode.UntilStopped });
        byHand.Start();
        _byHand = byHand;

        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Live(recorder, 1, "9,Zoe");
        Live(recorder, 600, End);
        LaserCaptureRecordingResult result = await byHand.StopAsync();
        Close(recorder);

        Assert.AreEqual(3, result.Packets);
        Assert.AreEqual(3, Games().Single().Packets);

        // Only the automatic one hides letters: they share the same bytes on the way in.
        LaserCapture kept = LaserCaptureReader.Parse(Encoding.UTF8.GetString(file.ToArray()));
        Assert.AreEqual("9,Zoe", Encoding.Latin1.GetString(kept.Packets[1].Payload));
    }

    [TestMethod]
    public void AReplay_IsNeverKept_AndARealGameThatInterruptsItIsKeptOnce()
    {
        LaserGameRecorder recorder = NewRecorder();
        Assert.IsTrue(_pipeline.SwitchSource(LaserPacketSource.Replay));
        Replay(Start);
        Live(recorder, 0, "9,idle");
        Replay(End);
        Live(recorder, 1, "9,idle");
        Replay(Start);
        Live(recorder, 100, Start);
        Replay(End);
        Live(recorder, 700, End);
        Close(recorder);

        RecordedLaserGameDTO game = Games().Single();
        Assert.AreEqual(Now.AddSeconds(100), game.StartedUtc);
        Assert.AreEqual(Now.AddSeconds(700), game.EndedUtc);
    }

    [TestMethod]
    public async Task Letters_AreHidden_AndTheLengthIsKept()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Live(recorder, 1, "7,Zoë Smith,12");
        Live(recorder, 2, End);
        Close(recorder);

        RecordedLaserGameDTO game = Games().Single();
        Assert.AreEqual(1, game.Unrecognised);

        RecordedLaserPacketDTO packet = (await PacketsAsync(game.Id, new() { UnrecognisedOnly = true })).Packets.Single();
        Assert.AreEqual("7,xxx xxxxx,12", Encoding.Latin1.GetString(packet.Payload));
        Assert.IsTrue(packet.Masked);
        Assert.AreEqual(2, packet.Number);
        Assert.AreEqual(2, (await PacketsAsync(game.Id)).Packets.Count(x => !x.Masked));

        // Not in the file as text or as hex.
        string file = File.ReadAllText(LaserGameFiles.PathFor(_folder, Now));
        Assert.IsFalse(file.Contains("Smith") || file.Contains(Convert.ToHexStringLower("Smith"u8)));
    }

    [TestMethod]
    public async Task Packets_AreGivenAPageAtATime()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);

        for (int i = 1; i <= 9; i++)
        {
            Live(recorder, i, $"5,{i},1,2");
        }

        Close(recorder);

        List<int> seen = [];
        int? after = 0;

        while (after is int from)
        {
            LaserPacketPageDTO page = await PacketsAsync("20261228-120000", new() { After = from, MaxPackets = 4 });
            seen.AddRange(page.Packets.Select(x => x.Number));
            after = page.After;
        }

        CollectionAssert.AreEqual(Enumerable.Range(1, 10).ToArray(), seen);
        CollectionAssert.AreEqual(new[] { 3, 4 }, (await PacketsAsync("20261228-120000", new() { FromSeconds = 2, ToSeconds = 3 })).Packets.Select(x => x.Number).ToArray());
    }

    [TestMethod]
    public void AGameThatGoesQuiet_IsFinishedOff_AndCarriesOnAsAnotherIfItComesBack()
    {
        LaserGameRecorder recorder = NewRecorder(new() { TickEvery = TimeSpan.FromMilliseconds(10) });
        Live(recorder, 0, Start);
        _clock.UtcNow = Now.AddMinutes(6);
        Assert.IsTrue(SpinWait.SpinUntil(() => Games() is [{ Packets: 1 }], TimeSpan.FromSeconds(10)));
        Assert.IsNull(Games()[0].EndedUtc);

        // Switched off mid-game, then on again: not a game until the box says there is one.
        Live(recorder, 400, Score);
        Live(recorder, 401, Timing);
        Close(recorder);
        CollectionAssert.AreEqual(new[] { "20261228-120641", "20261228-120000" }, Games().Select(x => x.Id).ToArray());
    }

    [TestMethod]
    public void WhatARecordingCutOffByACrashHeld_CanStillBeRead()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Live(recorder, 1, Timing);
        Close(recorder);

        string path = LaserGameFiles.PathFor(_folder, Now);
        string[] lines = File.ReadAllLines(path);
        File.WriteAllText(path, string.Join('\n', lines[..2]) + "\n{\"t\":10");

        RecordedLaserGameDTO game = Games().Single();
        Assert.IsNull(game.Packets);
        Assert.IsNull(game.EndedUtc);
        Assert.HasCount(1, PacketsAsync(game.Id).Result.Packets);
    }

    [TestMethod]
    public void OldGames_AreDeleted_AndNothingElseIs()
    {
        Directory.CreateDirectory(_folder);

        foreach (string name in new[] { "game-20261213-120000.lanyardcap", "game-20261215-120000.lanyardcap", "game-notes.lanyardcap", "other.txt" })
        {
            File.WriteAllText(Path.Combine(_folder, name), "1234567890");
        }

        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Close(recorder);

        CollectionAssert.AreEqual(new[] { "game-20261215-120000.lanyardcap", "game-20261228-120000.lanyardcap", "game-notes.lanyardcap", "other.txt" },
            Directory.GetFiles(_folder).Select(x => Path.GetFileName(x)).Order().ToArray());

        // The limit on them all together.
        LaserGameRecorder small = NewRecorder(new() { MaxTotalBytes = 1 });
        Live(small, 3600, Timing);
        Close(small);
        Assert.AreEqual("20261228-130000", Games().Single().Id);
    }

    [TestMethod]
    public void WithTheDiskFull_NothingIsKept_AndItSaysWhy_AndRecoversByItself()
    {
        long free = 5;
        LaserGameRecorder recorder = NewRecorder(new() { TickEvery = TimeSpan.FromMilliseconds(10) }, freeBytes: () => Volatile.Read(ref free));
        Live(recorder, 0, Start);
        Assert.IsTrue(SpinWait.SpinUntil(() => recorder.Problem != null, TimeSpan.FromSeconds(10)));
        StringAssert.Contains(recorder.Problem, "nearly full");
        Assert.IsEmpty(Games());

        // Between games too, or it would go on saying so until the next one.
        Volatile.Write(ref free, long.MaxValue);
        _clock.UtcNow = Now.AddSeconds(61);
        Assert.IsTrue(SpinWait.SpinUntil(() => recorder.Problem == null, TimeSpan.FromSeconds(10)));

        Live(recorder, 62, Timing);
        Close(recorder);
        Assert.HasCount(1, Games());
    }

    [TestMethod]
    public void AFolderThatCantBeMade_CostsRecordings_AndNothingThrows()
    {
        LaserGameRecorder recorder = NewRecorder(prepare: _ => throw new UnauthorizedAccessException());
        Live(recorder, 0, Start);
        Live(recorder, 1, End);
        Close(recorder);

        Assert.IsEmpty(Games());
        StringAssert.Contains(recorder.Problem, "couldn't write");
        Assert.AreEqual(GameStatus.NotStarted, _state.GetGameStatus());
    }

    // The box sends one about every four seconds, whatever is going on.
    [TestMethod]
    public void ABlankStatus_IsKept_ButIsntAPacketLanyardCouldntRead()
    {
        LaserGameRecorder recorder = NewRecorder();
        Live(recorder, 0, Start);
        Live(recorder, 4, "4, ,0");
        Live(recorder, 8, "4, ,0");
        Live(recorder, 600, End);
        Close(recorder);

        RecordedLaserGameDTO game = Games().Single();
        Assert.AreEqual((4L, 0L), (game.Packets, game.Unrecognised));
        Assert.AreEqual(Now.AddSeconds(600), game.EndedUtc);
    }

    [TestMethod]
    [DataRow("../laser-games/game-20261228-120000")]
    [DataRow("20261228-120000/..")]
    [DataRow("")]
    public async Task AnythingThatIsntAGamesId_FindsNothing(string id) =>
        Assert.IsNull(await LaserGameHistoryReader.ReadPacketsAsync(_folder, new() { GameId = id }, CancellationToken.None));

    [TestMethod]
    [DataRow(Start, true, "Game status")]
    [DataRow(Timing, true, "Time left")]
    [DataRow(Score, true, "Player score")]
    [DataRow("2,0,100", true, "Team score")]
    [DataRow("5,11,1,2,0,0,0,0", true, "Hit")]
    [DataRow("4,0170@01615@004@001,0", true, "Game settings")]
    [DataRow("4,@004   @01610  @0172,0", true, "Game settings")]
    [DataRow("4, ,0", true, "Game status")]
    [DataRow("4,@099,0", false, "Not recognised")]
    [DataRow("3,1,0", false, "Not recognised")]
    [DataRow("8,1", false, "Not recognised")]
    [DataRow("hello", false, "Not recognised")]
    public void Describe_SaysWhatLanyardUnderstood(string payload, bool recognised, string kind)
    {
        LaserPacketDescription description = LaserPacketDescriber.Describe(Encoding.Latin1.GetBytes(payload));

        Assert.AreEqual(recognised, description.Recognised);
        Assert.AreEqual(kind, description.Kind);
    }
}
