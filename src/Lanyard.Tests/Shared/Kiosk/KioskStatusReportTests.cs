using Lanyard.Shared.Kiosk;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Kiosk;

[TestClass]
public class KioskStatusReportTests
{
    // Long enough for a step that works, however busy the machine running the tests is.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(20);

    private readonly KeptLog _log = new();
    private readonly List<string> _sent = [];
    private int _ready;

    private KioskStatusReport Build(Func<Task> sendMusic, params KioskStatusReport.Step[] equipment) =>
        new(sendMusic, equipment, () => Interlocked.Increment(ref _ready), _log, Limit, retryDelay: TimeSpan.FromMilliseconds(20));

    private Task SendMusic() => Send("music");

    private Task Send(string what)
    {
        lock (_sent)
        {
            _sent.Add(what);
        }

        return Task.CompletedTask;
    }

    private KioskStatusReport.Step Works(string name) => new(name, () => Send(name));

    // The live fault: the lighting adapter's driver never answered, so no song end was ever sent.
    [TestMethod]
    public async Task EquipmentThatNeverAnswers_StopsNeitherTheNextSongNorTheOtherLists()
    {
        using ManualResetEventSlim driver = new(false);
        KioskStatusReport report = Build(SendMusic, Works("screens"), Hangs("lighting adapters", driver), Works("network cards"));

        await report.SendAsync().WaitAsync(Plenty);

        Assert.AreEqual(1, _ready, "The server knows the queue, so it can be told a song ended.");
        CollectionAssert.AreEqual(new[] { "music", "screens", "network cards" }, _sent);
        Assert.IsTrue(_log.Has(LogLevel.Warning, "lighting adapters"), "The log has to name the step that got stuck.");

        driver.Set();
    }

    [TestMethod]
    public async Task ReadyBeforeAnyEquipmentIsLookedAt()
    {
        int readyWhenEquipmentStarted = -1;
        KioskStatusReport report = Build(SendMusic, new KioskStatusReport.Step("screens", () =>
        {
            readyWhenEquipmentStarted = _ready;
            return Task.CompletedTask;
        }));

        await report.SendAsync().WaitAsync(Plenty);

        Assert.AreEqual(1, readyWhenEquipmentStarted);
    }

    [TestMethod]
    public async Task NotReadyUntilTheServerHasTheMusic()
    {
        TaskCompletionSource server = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KioskStatusReport report = new(() => server.Task, [], () => Interlocked.Increment(ref _ready), _log, Plenty);

        Task sending = report.SendAsync();
        await Task.Delay(50);
        Assert.AreEqual(0, _ready, "A server that doesn't know the queue drops a song end.");

        server.SetResult();
        await sending.WaitAsync(Plenty);
        Assert.AreEqual(1, _ready);
    }

    [TestMethod]
    public async Task MusicThatCouldNotBeSent_IsSentAgain_WithoutHoldingUpTheEquipment()
    {
        int attempts = 0;
        KioskStatusReport report = Build(
            () => Interlocked.Increment(ref attempts) < 3 ? throw new InvalidOperationException("server busy") : SendMusic(),
            Works("screens"));

        await report.SendAsync().WaitAsync(Plenty);
        CollectionAssert.Contains(_sent, "screens");

        await UntilAsync(() => Volatile.Read(ref _ready) == 1);
        Assert.AreEqual(3, attempts);
    }

    // Sent twice, the older one would later tell the server that a song from before is still playing.
    [TestMethod]
    public async Task ServerThatIsSlow_IsWaitedFor_AndNotSentTheMusicTwice()
    {
        TaskCompletionSource server = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        KioskStatusReport report = new(() =>
        {
            Interlocked.Increment(ref attempts);
            return server.Task;
        }, [], () => Interlocked.Increment(ref _ready), _log, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(5));

        await report.SendAsync().WaitAsync(Plenty);
        await Task.Delay(100);
        Assert.AreEqual(0, _ready);
        Assert.IsTrue(_log.Has(LogLevel.Warning, "hasn't acknowledged"));

        server.SetResult();
        await UntilAsync(() => Volatile.Read(ref _ready) == 1);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public async Task ConnectionLostWhileSending_IsNotReady()
    {
        TaskCompletionSource server = new(TaskCreationOptions.RunContinuationsAsynchronously);
        KioskStatusReport report = new(() => server.Task, [Works("screens")], () => Interlocked.Increment(ref _ready), _log, Plenty);

        Task sending = report.SendAsync();
        report.Disconnected();
        server.SetResult();
        await sending.WaitAsync(Plenty);

        Assert.AreEqual(0, _ready);
        Assert.AreEqual(0, _sent.Count, "The next connection sends everything again.");
    }

    [TestMethod]
    public async Task StuckStep_IsNotStartedAgainOnEveryReconnect()
    {
        using ManualResetEventSlim driver = new(false);
        int started = 0;
        KioskStatusReport report = Build(SendMusic, new KioskStatusReport.Step("lighting adapters", () =>
        {
            Interlocked.Increment(ref started);
            driver.Wait();
            return Task.CompletedTask;
        }));

        for (int i = 0; i < 5; i++)
        {
            await report.SendAsync().WaitAsync(Plenty);
            report.Disconnected();
        }

        Assert.AreEqual(1, started, "Each one would hold on to another thread for good.");
        Assert.AreEqual(5, _ready);

        // Once the driver answers, the next connection asks it again.
        driver.Set();
        await UntilAsync(() => _log.Has(LogLevel.Information, "finished after"));
        await report.SendAsync().WaitAsync(Plenty);
        Assert.AreEqual(2, started);
    }

    [TestMethod]
    public async Task StepThatFails_DoesNotStopTheRest()
    {
        KioskStatusReport report = Build(SendMusic,
            new KioskStatusReport.Step("screens", () => throw new InvalidOperationException("no screens")), Works("network cards"));

        await report.SendAsync().WaitAsync(Plenty);

        CollectionAssert.Contains(_sent, "network cards");
        Assert.IsTrue(_log.Has(LogLevel.Error, "screens"));
    }

    // A quick reconnect can overlap a step still sending on the connection that has gone.
    [TestMethod]
    public async Task ReconnectDuringAStep_SendsThatListAgain()
    {
        TaskCompletionSource oldConnection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        KioskStatusReport report = new(SendMusic,
            [new KioskStatusReport.Step("screens", () => Interlocked.Increment(ref calls) == 1 ? oldConnection.Task : Send("screens"))],
            () => Interlocked.Increment(ref _ready), _log, Plenty);

        Task first = report.SendAsync();
        await UntilAsync(() => Volatile.Read(ref calls) == 1);
        report.Disconnected();
        Task second = report.SendAsync();
        oldConnection.SetException(new InvalidOperationException("connection lost"));

        await Task.WhenAll(first, second).WaitAsync(Plenty);
        CollectionAssert.Contains(_sent, "screens");
    }

    private static KioskStatusReport.Step Hangs(string name, ManualResetEventSlim until) => new(name, () =>
    {
        until.Wait();
        return Task.CompletedTask;
    });

    private static async Task UntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource giveUp = new(Plenty);

        while (!condition())
        {
            await Task.Delay(5, giveUp.Token);
        }
    }

    private sealed class KeptLog : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        public bool Has(LogLevel level, string text)
        {
            lock (_lines)
            {
                return _lines.Any(x => x.Level == level && x.Text.Contains(text));
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
