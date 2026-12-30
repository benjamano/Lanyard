using System.Net;
using Lanyard.Application.Services.Authentication;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Kiosk;
using Lanyard.Tests.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// The server side of the virtual kiosk needs no Windows, so it's checked with the other Postgres
// tests. That way a change that breaks it shows up in CI even when no scenario ran.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class VirtualKioskServerTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Server_ThroughTheCable_ServesTheKioskPagesFilesAndPairsAKiosk()
    {
        await using PostgresTestDatabase database = await PostgresTestDatabase.CreateAsync();
        using LineLog log = new(Path.Combine(Path.GetTempPath(), $"virtual-kiosk-server-{Guid.NewGuid():N}.log"));
        await using VirtualKioskServer server = VirtualKioskServer.Start(database, log);
        await using NetworkCable cable = NetworkCable.To(server.Port);
        using HttpClient http = new() { BaseAddress = cable.Url };

        // What the kiosk's browser needs before a show can appear. A test host that can't find the
        // app's wwwroot answers these with 404 and the screen just stays black.
        foreach (string path in new[] { "/css/showPlayer.css", "/js/showPlayer.js", "/_framework/blazor.web.js" })
        {
            using HttpResponseMessage response = await http.GetAsync(path, TestContext.CancellationToken);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
        }

        Guid clientId = Guid.NewGuid();
        PairingScreen screen = new();
        KioskEnrolmentClient kiosk = new(http, new CredentialInMemory(), screen, TestContext.WriteLine);
        Task<string> pairing = kiosk.EnsureCredentialAsync(clientId, "Test PC", "1.0.0", legacySecret: null, TestContext.CancellationToken);

        string code = await screen.Code.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        Result<Guid> approved = await server.AsAdminAsync(services => services.GetRequiredService<IKioskEnrolmentService>().ApproveAsync(code, "Test kiosk", locationId: null));

        Assert.IsTrue(approved.IsSuccess, approved.Error);
        Assert.IsFalse(string.IsNullOrWhiteSpace(await pairing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken)));

        await using ApplicationDbContext db = await server.OpenDatabaseAsync();
        Client? client = await db.Clients.AsNoTracking().FirstOrDefaultAsync(x => x.Id == clientId, TestContext.CancellationToken);
        Assert.AreEqual("Test kiosk", client?.Name);
    }

    private sealed class CredentialInMemory : IKioskCredentialStore
    {
        private string? _credential;

        public string? Load() => _credential;
        public void Save(string credential) => _credential = credential;
        public void Delete() => _credential = null;
    }

    private sealed class PairingScreen : IKioskPairingDisplay
    {
        public TaskCompletionSource<string> Code { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ShowCode(string pairingCode, DateTime expiresUtc) => Code.TrySetResult(pairingCode);
        public void ShowStatus(string message) { }
        public void Close() { }
    }
}
