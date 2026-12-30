using System.Collections.Concurrent;
using System.Diagnostics;
using Lanyard.Application.Services;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// What a kiosk with two screens is sent, over the real hub, when one of them is opened again.
[TestClass]
public class KioskWindowsHubTests
{
    private sealed class LogLines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }

    private static HubConnection Connect(WebApplicationFactory<Program> factory, string credential) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "websocket?dmxBatch=1"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(credential);
            })
            .Build();

    private static async Task<Guid[]> AddShowsAsync(WebApplicationFactory<Program> factory, Guid clientId)
    {
        await using ApplicationDbContext ctx = await factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync();
        int companyId = await KioskTestSupport.GetSeedCompanyIdAsync(factory);
        Guid[] shows = [Guid.NewGuid(), Guid.NewGuid()];

        for (int display = 0; display < 2; display++)
        {
            ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = shows[display], CompanyId = companyId, Name = $"Show {display}", IsActive = true });
            ctx.ClientProjectionSettings.Add(new ClientProjectionSettings { Id = Guid.NewGuid(), ClientId = clientId, DisplayIndex = display, ProjectionProgramId = shows[display], Width = 1920, Height = 1080, IsActive = true });
        }

        await ctx.SaveChangesAsync();

        return shows;
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 400; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Waited 20 seconds for {what}.");
    }

    [TestMethod]
    public async Task OnlyTheOneScreenIsClosed_ThenTheKioskIsSentItsShows()
    {
        await using CustomWebApplicationFactory factory = new();
        Guid clientId = Guid.NewGuid();
        string credential = await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId);
        Guid[] shows = await AddShowsAsync(factory, clientId);
        await using HubConnection kiosk = Connect(factory, credential);
        ConcurrentQueue<string> sent = new();

        kiosk.On<int>("CloseTemporaryProjectionWindow", display => sent.Enqueue($"close {display}"));
        kiosk.On<List<ClientProjectionSettingsDTO>>("ReceiveProjectionPrograms", x =>
            sent.Enqueue("shows " + string.Join(",", x.OrderBy(s => s.DisplayIndex).Select(s => Array.IndexOf(shows, s.ProjectionProgram.Id)))));
        kiosk.On<List<ClientProjectionWindowDTO>>(ClientHubMethods.ListProjectionWindows, () => [new ClientProjectionWindowDTO { DisplayIndex = 1, ProgramId = shows[1], IsLoaded = true }]);

        await kiosk.StartAsync();
        await UntilAsync(() => !sent.IsEmpty, "the kiosk's shows as it connects");
        sent.Clear();

        IKioskWindows windows = factory.Services.GetRequiredService<IKioskWindows>();
        Assert.AreEqual(shows[1], (await windows.ListAsync(kiosk.ConnectionId!, CancellationToken.None)).Data!.Single().ProgramId);

        Assert.IsTrue((await windows.OpenAgainAsync(clientId, kiosk.ConnectionId!, 1, CancellationToken.None)).IsSuccess);
        await UntilAsync(() => sent.Count == 2, "both messages");
        CollectionAssert.AreEqual(new[] { "close 1", "shows 0,1" }, sent.ToArray());

        // Nothing to open there, so nothing is closed.
        sent.Clear();
        Assert.IsFalse((await windows.OpenAgainAsync(clientId, kiosk.ConnectionId!, 2, CancellationToken.None)).IsSuccess);
        await Task.Delay(300);
        Assert.IsEmpty(sent);
    }

    [TestMethod]
    public async Task AKioskAppTooOldToSayWhatItHasOpen_Fails()
    {
        await using CustomWebApplicationFactory factory = new();
        Guid clientId = Guid.NewGuid();
        await using HubConnection kiosk = Connect(factory, await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId));
        await kiosk.StartAsync();

        Assert.IsFalse((await factory.Services.GetRequiredService<IKioskWindows>().ListAsync(kiosk.ConnectionId!, CancellationToken.None)).IsSuccess);
    }

    [TestMethod]
    public async Task TheTokenAKioskIsGiven_CarriesItsEnrolment_AndIsNeverLoggedOrTraced()
    {
        LogLines log = new();
        ConcurrentQueue<Activity> traced = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = traced.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        await using WebApplicationFactory<Program> factory = new CustomWebApplicationFactory()
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(log)));
        Guid clientId = Guid.NewGuid();
        await using HubConnection kiosk = Connect(factory, await KioskTestSupport.RegisterKioskWithCredentialAsync(factory, clientId));
        Guid[] shows = await AddShowsAsync(factory, clientId);
        await kiosk.StartAsync();
        string token = "";

        // The kiosk's id is only on record a moment after it connects.
        for (int i = 0; i < 100 && token.Length == 0; i++)
        {
            token = await kiosk.InvokeAsync<string>("IssueKioskToken");
            await Task.Delay(20);
        }

        ViewerTokenDetails? details = factory.Services.GetRequiredService<IVideoStreamTokenService>().ReadViewerToken(clientId, token);
        Assert.IsNotNull(details?.CredentialId);
        Assert.AreEqual(await KioskTestSupport.GetSeedCompanyIdAsync(factory), details.CompanyId);

        using HttpClient browser = factory.CreateClient();
        using HttpResponseMessage page = await browser.GetAsync($"/kiosk/{clientId}/{shows[0]}?display=0&temporary=false&token={Uri.EscapeDataString(token)}");
        Assert.IsTrue(page.IsSuccessStatusCode);

        // A request's trace ends a moment after its answer.
        await UntilAsync(() => traced.Any(x => x.TagObjects.Any(t => t.Value?.ToString()?.Contains($"/kiosk/{clientId}") == true)), "the page's request to be traced");
        Assert.IsFalse(traced.Any(x => x.DisplayName.Contains(token) || x.TagObjects.Any(t => t.Value?.ToString()?.Contains(token) == true)
            || x.Events.Any(e => e.Tags.Any(t => t.Value?.ToString()?.Contains(token) == true))));
        Assert.IsNotEmpty(log.Lines);
        Assert.IsFalse(log.Lines.Any(x => x.Contains(token)));
    }
}
