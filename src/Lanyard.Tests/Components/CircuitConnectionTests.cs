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
        CircuitConnection connection = new();
        Assert.IsTrue(connection.WhenConnectedAsync(CancellationToken.None).IsCompletedSuccessfully);

        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        Task waiting = connection.WhenConnectedAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);

        await connection.OnConnectionUpAsync(null!, CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(connection.WhenConnectedAsync(CancellationToken.None).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task WhenConnected_StopsWaitingWhenThePageIsThrownAway()
    {
        CircuitConnection connection = new();
        await connection.OnConnectionDownAsync(null!, CancellationToken.None);
        using CancellationTokenSource thrownAway = new();
        Task waiting = connection.WhenConnectedAsync(thrownAway.Token);

        await thrownAway.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => waiting);
    }
}
