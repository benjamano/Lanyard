using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.SignalR;
using Lanyard.Tests.Services.Clients;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Integration;

// RunSelfTest is an untyped string on both sides, and a mismatch silently drops the call, so this
// drives the real service through the real /websocket hub to a SignalR client registered with the
// same ClientHubMethods constant the kiosk uses.
[TestClass]
public class KioskSelfTestHubIntegrationTests
{
    private static WebApplicationFactory<Program> CreateFactory()
    {
        return new CustomWebApplicationFactory()
            .WithWebHostBuilder(_ => { });
    }

    private static HubConnection CreateKioskConnection(WebApplicationFactory<Program> factory, string token)
    {
        Uri hubUrl = new(factory.Server.BaseAddress, "websocket?dmxBatch=1");

        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
    }

    private static async Task<Client> WaitUntilConnectedAsync(WebApplicationFactory<Program> factory, Guid clientId)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using IServiceScope scope = factory.Services.CreateScope();
            IClientService clients = scope.ServiceProvider.GetRequiredService<IClientService>();
            Result<bool> connected = await clients.IsClientConnectedAsync(clientId);

            if (connected.IsSuccess && connected.Data)
            {
                return (await clients.GetClientFromIdAsync(clientId)).Data!;
            }

            await Task.Delay(100);
        }

        Assert.Fail("The test kiosk never showed as connected.");
        return null!;
    }

    private const SelfTestParts Beep = SelfTestParts.Speakers | SelfTestParts.Beep;

    // The test host has no signed-in user, so its scopes are the system tenant the service refuses.
    // Stand in an Admin of the kiosk's company; everything else is the real container's.
    private static async Task<Result<KioskSelfTestRunView>> RunAsAdminAsync(WebApplicationFactory<Program> factory, Client client, SelfTestParts parts, TimeSpan? replyTimeout = null)
    {
        using IServiceScope scope = factory.Services.CreateScope();

        Mock<ISecurityService> security = new();
        security.Setup(s => s.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);
        security.Setup(s => s.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok("integration-admin"));

        KioskSelfTestExecutor executor = ActivatorUtilities.CreateInstance<KioskSelfTestExecutor>(scope.ServiceProvider);
        executor.ReplyTimeout = replyTimeout ?? KioskSelfTestExecutor.DefaultReplyTimeout;

        KioskSelfTestService service = ActivatorUtilities.CreateInstance<KioskSelfTestService>(
            scope.ServiceProvider,
            (ITenantContext)new KioskSelfTestServiceTests.TestTenant(client.CompanyId),
            (IKioskSelfTestExecutor)executor,
            security.Object);

        // The test kiosk doesn't say which version it is.
        await using (ApplicationDbContext ctx = await scope.ServiceProvider.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            (await ctx.Clients.SingleAsync(x => x.Id == client.Id)).ReportedClientVersion = SelfTestPicks.MinimumClientVersion;
            await ctx.SaveChangesAsync();
        }

        return await service.RunAsync(client.Id, parts);
    }

    [TestMethod]
    public async Task RunSelfTest_RoundTripsThroughTheRealHub_AndIsStored()
    {
        await using WebApplicationFactory<Program> factory = CreateFactory();
        Guid clientId = Guid.NewGuid();
        // Registered with its own credential first: the hub only accepts kiosks that have one.
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId);
        await using HubConnection kiosk = CreateKioskConnection(factory, token);

        KioskSelfTestRequestDTO? received = null;

        kiosk.On<KioskSelfTestRequestDTO, KioskSelfTestResultDTO>(ClientHubMethods.RunSelfTest, request =>
        {
            received = request;

            return new KioskSelfTestResultDTO
            {
                RunId = request.RunId,
                ClientVersion = "1.0.42",
                StartedUtc = DateTime.UtcNow,
                FinishedUtc = DateTime.UtcNow,
                Checks =
                [
                    SelfTestRules.Check(SelfTestCheckKeys.AudioTone, SelfTestOutcome.Pass, null, "Played a one-second beep."),
                    SelfTestRules.Check(SelfTestCheckKeys.DmxFlash, SelfTestOutcome.Skipped, SelfTestCodes.OutputLive, "Not flashed because the lights are in use.")
                ]
            };
        });

        await kiosk.StartAsync();
        Client client = await WaitUntilConnectedAsync(factory, clientId);

        Result<KioskSelfTestRunView> result = await RunAsAdminAsync(factory, client, Beep | SelfTestParts.Lights | SelfTestParts.Flash);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNotNull(received);
        Assert.IsTrue(received.FlashDmx);
        Assert.AreEqual(Beep | SelfTestParts.Lights | SelfTestParts.Flash, received.Parts);
        Assert.IsTrue(received.ExpectGameMessages);
        Assert.AreEqual(ClientSelfTestStatus.Completed, result.Data!.Status);
        Assert.AreEqual(1, result.Data.Count(SelfTestOutcome.Skipped));
        StringAssert.Contains(result.Data.Groups.Single(g => g.Group == SelfTestCheckKeys.GroupDmx).Checks.Single().Hint, "Stop the lighting scene");

        using IServiceScope scope = factory.Services.CreateScope();
        Mock<ISecurityService> security = new();
        security.Setup(s => s.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);
        KioskSelfTestService reader = ActivatorUtilities.CreateInstance<KioskSelfTestService>(
            scope.ServiceProvider, (ITenantContext)new KioskSelfTestServiceTests.TestTenant(client.CompanyId), security.Object);

        Result<List<KioskSelfTestRunView>> history = await reader.GetHistoryAsync(clientId);
        Assert.AreEqual(result.Data.Id, history.Data!.Single().Id);
    }

    [TestMethod]
    public async Task RunSelfTest_ExplainsWhenTheKioskHasNoHandler()
    {
        // A kiosk on a client from before the self-test: connected, nothing registered.
        await using WebApplicationFactory<Program> factory = CreateFactory();
        Guid clientId = Guid.NewGuid();
        // Registered with its own credential first: the hub only accepts kiosks that have one.
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId);
        await using HubConnection kiosk = CreateKioskConnection(factory, token);

        await kiosk.StartAsync();
        Client client = await WaitUntilConnectedAsync(factory, clientId);

        Result<KioskSelfTestRunView> result = await RunAsAdminAsync(factory, client, Beep);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(ClientSelfTestStatus.KioskTooOld, result.Data!.Status);
        StringAssert.Contains(result.Data.Error, "older Lanyard Client");
    }

    [TestMethod]
    public async Task RunSelfTest_AKioskThatNeverAnswers_IsStoredAsTimedOut()
    {
        // Found driving the real UI: SignalR fails a cancelled client result with a HubException,
        // which read as "kiosk too old" until the service checked its own token.
        await using WebApplicationFactory<Program> factory = CreateFactory();
        Guid clientId = Guid.NewGuid();
        // Registered with its own credential first: the hub only accepts kiosks that have one.
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId);
        await using HubConnection kiosk = CreateKioskConnection(factory, token);

        kiosk.On<KioskSelfTestRequestDTO, KioskSelfTestResultDTO>(ClientHubMethods.RunSelfTest, async request =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            return new KioskSelfTestResultDTO { RunId = request.RunId };
        });

        await kiosk.StartAsync();
        Client client = await WaitUntilConnectedAsync(factory, clientId);

        Result<KioskSelfTestRunView> result = await RunAsAdminAsync(factory, client, Beep, replyTimeout: TimeSpan.FromSeconds(1));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(ClientSelfTestStatus.TimedOut, result.Data!.Status);
    }
}
