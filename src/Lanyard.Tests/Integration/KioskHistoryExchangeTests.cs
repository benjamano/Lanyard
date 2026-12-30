using Lanyard.Application.Services;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Over a real connection, because how SignalR reports a kiosk that doesn't answer isn't what its types suggest.
[TestClass]
public class KioskHistoryExchangeTests
{
    private readonly CustomWebApplicationFactory _factory = new();
    private readonly TaskCompletionSource<bool> _never = new();

    [TestCleanup]
    public void CleanUp()
    {
        _never.TrySetResult(false);
        _factory.Dispose();
    }

    private async Task<(HubConnection Kiosk, Guid Id)> ConnectAsync(Action<HubConnection> register)
    {
        Guid id = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id, ApplicationDbContext.SeedPlay2DayCompanyId);
        HubConnection kiosk = KioskTestSupport.CreateCredentialConnection(_factory, token, id);
        register(kiosk);
        await kiosk.StartAsync();

        return (kiosk, id);
    }

    private KioskHistoryExchange NewExchange(TimeSpan accept, TimeSpan answer) =>
        new(_factory.Services.GetRequiredService<IHubContext<SignalRControlHub>>(), NullLogger<KioskHistoryExchange>.Instance) { AcceptTimeout = accept, AnswerTimeout = answer };

    [TestMethod]
    public async Task AFrozenKiosk_IsntCalledTooOld()
    {
        (HubConnection kiosk, Guid id) = await ConnectAsync(x => x.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, _ => _never.Task));
        await using HubConnection _ = kiosk;

        Result<KioskHistoryReplyDTO> result = await NewExchange(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10)).AskAsync(id, kiosk.ConnectionId!, new());

        StringAssert.Contains(result.Error, "didn't answer in time");
    }

    [TestMethod]
    public async Task AKioskThatSaysItWillLook_AndNeverAnswers_IsGivenUpOn()
    {
        (HubConnection kiosk, Guid id) = await ConnectAsync(x => x.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, _ => true));
        await using HubConnection _ = kiosk;

        Result<KioskHistoryReplyDTO> result = await NewExchange(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(300)).AskAsync(id, kiosk.ConnectionId!, new());

        StringAssert.Contains(result.Error, "didn't answer in time");
    }

    [TestMethod]
    public async Task AKioskThatDropsWhileBeingAsked_IsSaidToHaveDisconnected()
    {
        TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (HubConnection kiosk, Guid id) = await ConnectAsync(x => x.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, _ =>
        {
            asked.TrySetResult();
            return _never.Task;
        }));

        Task<Result<KioskHistoryReplyDTO>> asking = NewExchange(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(10)).AskAsync(id, kiosk.ConnectionId!, new());
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Stopping waits for the handler, so the drop is seen by the server first.
        Task stopping = kiosk.StopAsync();
        Result<KioskHistoryReplyDTO> result = await asking.WaitAsync(TimeSpan.FromSeconds(15));
        _never.TrySetResult(false);
        await stopping;
        await kiosk.DisposeAsync();

        StringAssert.Contains(result.Error, "just disconnected");
    }
}
