using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Hundreds of tests start a server each, so one that stays in memory after it's disposed soon adds up to gigabytes.
[TestClass]
public class TestServerMemoryTests
{
    [TestMethod]
    public async Task ADisposedServer_IsReleased()
    {
        // The agent tools' library remembers the first 512 tools it sees, which keeps the first server or two for good.
        await StartAndDisposeAsync();
        await StartAndDisposeAsync();
        WeakReference server = await StartAndDisposeAsync();

        // An HTTP client's handler keeps its server until .NET's next tidy-up of them, every 10 seconds. Collecting
        // pauses the tests running alongside this one, so not too often.
        for (int i = 0; i < 30 && server.IsAlive; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.IsFalse(server.IsAlive, "Something still holds a server that was disposed. A memory dump's gcroot says what.");
    }

    // On its own, so that nothing here is still holding the server when it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> StartAndDisposeAsync()
    {
        await using CustomWebApplicationFactory own = new();
        await using WebApplicationFactory<Program> factory = own.WithWebHostBuilder(_ => { });

        using (HttpClient client = factory.CreateClient())
        {
            (await client.GetAsync("/login")).EnsureSuccessStatusCode().Dispose();
        }

        return new WeakReference(factory.Services);
    }
}
