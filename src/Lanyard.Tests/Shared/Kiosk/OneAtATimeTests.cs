using Lanyard.Shared.Kiosk;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Kiosk;

[TestClass]
public class OneAtATimeTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task CallThatHangs_IsSharedByEveryoneWhoAsks()
    {
        using ManualResetEventSlim driver = new(false);
        int calls = 0;
        OneAtATime<int> listing = new(() =>
        {
            int call = Interlocked.Increment(ref calls);
            driver.Wait();
            return call;
        });

        Task<int>[] asked = [.. Enumerable.Range(0, 20).Select(_ => listing.RunAsync())];
        await Task.Delay(50);
        Assert.IsTrue(asked.All(x => !x.IsCompleted));

        driver.Set();
        Assert.IsTrue((await Task.WhenAll(asked).WaitAsync(Plenty)).All(x => x == 1), "One thread at most is ever stuck.");
        Assert.AreEqual(2, await listing.RunAsync().WaitAsync(Plenty), "Asked afresh once the last one has finished.");
    }

    [TestMethod]
    public async Task CallThatFails_IsTriedAgainNextTime()
    {
        int calls = 0;
        OneAtATime<int> listing = new(() => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("unplugged") : 7);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => listing.RunAsync());
        Assert.AreEqual(7, await listing.RunAsync().WaitAsync(Plenty));
    }
}
