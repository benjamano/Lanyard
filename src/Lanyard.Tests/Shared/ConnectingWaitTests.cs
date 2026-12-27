using Lanyard.Shared.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared;

[TestClass]
public class ConnectingWaitTests
{
    [TestMethod]
    public async Task WhileAsync_StillConnecting_WaitsUntilItHasConnected()
    {
        int looks = 0;
        bool connected = false;

        await ConnectingWait.WhileAsync(() =>
        {
            connected = ++looks == 4;
            return !connected;
        }, TimeSpan.FromSeconds(30));

        Assert.IsTrue(connected);
    }

    [TestMethod]
    public void WhileAsync_NotConnecting_DoesNotWait()
    {
        Assert.IsTrue(ConnectingWait.WhileAsync(() => false, TimeSpan.FromSeconds(30)).IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task WhileAsync_NeverConnects_GivesUp()
    {
        Task wait = ConnectingWait.WhileAsync(() => true, TimeSpan.FromMilliseconds(60));

        await wait.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
