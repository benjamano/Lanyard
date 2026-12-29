using Lanyard.App.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components;

// What stops a page whose browser has gone from asking for things, such as a camera.
[TestClass]
public class CircuitConnectionTests
{
    [TestMethod]
    public async Task WhenConnected_WaitsOnlyWhileTheBrowserIsAway()
    {
        CircuitConnection connection = new(TimeProvider.System);
        Assert.IsTrue(connection.WhenConnectedAsync(CancellationToken.None).IsCompletedSuccessfully);

        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        Task waiting = connection.WhenConnectedAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);

        await connection.OnConnectionUpAsync(null!, CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(connection.WhenConnectedAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task AwayFor_CountsFromWhenTheBrowserWent()
    {
        Clock clock = new();
        CircuitConnection connection = new(clock);
        clock.Seconds = 5;
        Assert.AreEqual(TimeSpan.Zero, connection.AwayFor);

        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        clock.Seconds = 12;
        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        Assert.AreEqual(TimeSpan.FromSeconds(7), connection.AwayFor);

        await connection.OnConnectionUpAsync(null!, CancellationToken.None);
        Assert.AreEqual(TimeSpan.Zero, connection.AwayFor);
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }

        public override long TimestampFrequency => 1;

        public override long GetTimestamp() => Seconds;
    }

    [TestMethod]
    public async Task WhenConnected_StopsWaitingWhenThePageIsThrownAway()
    {
        CircuitConnection connection = new(TimeProvider.System);
        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        using CancellationTokenSource thrownAway = new();
        Task waiting = connection.WhenConnectedAsync(thrownAway.Token);

        await thrownAway.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => waiting);
    }
}
