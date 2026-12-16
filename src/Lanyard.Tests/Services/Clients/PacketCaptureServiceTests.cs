using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class PacketCaptureServiceTests
{
    private const string ConnectionId = "connection-1";
    private const int CompanyId = 7;
    private const string AdminId = "admin-1";

    private sealed class Harness
    {
        public required PacketCaptureService Service { get; init; }
        public required Mock<ISingleClientProxy> Proxy { get; init; }
        public required PacketCaptureStore Store { get; init; }
        public required DbContextOptions<ApplicationDbContext> Options { get; init; }
        public Guid ClientId { get; init; }

        public List<(string Method, object?[] Args)> Sent { get; } = [];
    }

    private static Harness Build(
        bool connected = true,
        bool isAdmin = true,
        ITenantContext? tenant = null,
        Func<string, object?[], PacketCaptureCommandResultDTO>? kiosk = null,
        Exception? kioskThrows = null,
        string? reportedVersion = "1.0.51")
    {
        Guid clientId = Guid.NewGuid();
        Harness? harness = null;

        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));
        factory.Setup(f => f.CreateDbContext()).Returns(() => new ApplicationDbContext(options));

        Mock<IClientService> clientService = new();
        clientService.Setup(c => c.GetClientFromIdAsync(clientId))
            .ReturnsAsync(Result<Client?>.Ok(new Client { Id = clientId, CompanyId = CompanyId, Name = "Arena PC", MostRecentConnectionId = ConnectionId, ReportedClientVersion = reportedVersion }));
        clientService.Setup(c => c.GetClientFromIdAsync(It.Is<Guid>(id => id != clientId)))
            .ReturnsAsync(Result<Client?>.Ok(null));
        clientService.Setup(c => c.IsClientConnectedAsync(clientId)).ReturnsAsync(Result<bool>.Ok(connected));

        Mock<ISingleClientProxy> proxy = new();
        var invoke = proxy.Setup(p => p.InvokeCoreAsync<PacketCaptureCommandResultDTO>(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()));

        if (kioskThrows != null)
        {
            invoke.ThrowsAsync(kioskThrows);
        }
        else
        {
            invoke.ReturnsAsync((string method, object?[] args, CancellationToken _) =>
            {
                harness!.Sent.Add((method, args));
                return (kiosk ?? ((_, _) => PacketCaptureCommandResultDTO.Ok(new PacketCaptureStateDTO { Mode = PacketCaptureMode.Recording })))(method, args);
            });
        }

        Mock<IHubClients> hubClients = new();
        hubClients.Setup(c => c.Client(ConnectionId)).Returns(proxy.Object);

        Mock<IHubContext<SignalRControlHub>> hubContext = new();
        hubContext.Setup(h => h.Clients).Returns(hubClients.Object);

        Mock<ISecurityService> security = new();
        security.Setup(s => s.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(isAdmin);
        security.Setup(s => s.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok(AdminId));

        PacketCaptureStore store = new(TimeProvider.System);

        PacketCaptureService service = new(
            clientService.Object,
            hubContext.Object,
            store,
            factory.Object,
            tenant ?? new KioskSelfTestServiceTests.TestTenant(CompanyId),
            security.Object,
            NullLogger<PacketCaptureService>.Instance)
        {
            ReplyTimeout = TimeSpan.FromSeconds(2),
        };

        harness = new Harness { Service = service, Proxy = proxy, Store = store, Options = options, ClientId = clientId };

        return harness;
    }

    private static void AssertKioskNeverAsked(Harness h)
        => h.Proxy.Verify(p => p.InvokeCoreAsync<PacketCaptureCommandResultDTO>(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);

    private static async Task<Guid> SeedRecordingAsync(Harness h, bool fileActive = true, DateTime? deleted = null, DateTime? recordedAt = null, string? note = "Saturday 3pm")
    {
        await using ApplicationDbContext ctx = new(h.Options);

        Guid fileId = Guid.NewGuid();
        ctx.FileMetadata.Add(new FileMetadata { Id = fileId, CompanyId = CompanyId, FileName = "Laser game.lanyardcap", FilePath = "x", ContentType = "application/x-ndjson", UploadedBy = AdminId, IsActive = fileActive });

        if (!await ctx.Clients.AnyAsync(x => x.Id == h.ClientId))
        {
            ctx.Clients.Add(new Client { Id = h.ClientId, CompanyId = CompanyId, Name = "Arena PC" });
        }

        if (!await ctx.Users.AnyAsync(x => x.Id == AdminId))
        {
            ctx.Users.Add(new UserProfile { Id = AdminId, UserName = "sam", FirstName = "Sam", LastName = "Admin" });
        }

        PacketRecording recording = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = CompanyId,
            ClientId = h.ClientId,
            FileId = fileId,
            RecordedAtUtc = recordedAt ?? new DateTime(2026, 11, 28, 15, 0, 0, DateTimeKind.Utc),
            DurationMs = 900_000,
            PacketCount = 18_000,
            GameCount = 1,
            IsComplete = true,
            Note = note,
            RecordedByUserId = AdminId,
            DeleteDate = deleted,
        };

        ctx.PacketRecordings.Add(recording);
        await ctx.SaveChangesAsync();

        return recording.Id;
    }

    [TestMethod]
    public async Task OnlyAnAdmin_CanRecord()
    {
        Harness h = Build(isAdmin: false);

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO());

        Assert.IsFalse(result.IsSuccess);
        StringAssert.Contains(result.Error, "Admin");
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task TheSystemTenant_IsNeverLetThrough()
    {
        Harness h = Build(tenant: new KioskSelfTestServiceTests.TestTenant(null, isSystem: true));

        Assert.IsFalse((await h.Service.StartReplayAsync(h.ClientId, Guid.NewGuid(), 1, false)).IsSuccess);
        Assert.IsFalse((await h.Service.GetRecordingsAsync()).IsSuccess);
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task AnotherCompanysKiosk_IsNotFound()
    {
        Harness h = Build();

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(Guid.NewGuid(), new StartPacketRecordingRequestDTO());

        Assert.AreEqual("Couldn't find this kiosk.", result.Error);
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task ADisconnectedKiosk_IsRefused()
    {
        Harness h = Build(connected: false);

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO());

        StringAssert.Contains(result.Error, "isn't connected");
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task AKioskReportingAnOlderVersion_IsToldToUpdate_WithoutBeingAsked()
    {
        Harness h = Build(reportedVersion: "1.0.50");

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO());

        StringAssert.Contains(result.Error, "1.0.51");
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task AKioskWithNoHandler_IsToldToUpdate()
    {
        Harness h = Build(kioskThrows: new HubException("Client didn't provide a result."));

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO());

        StringAssert.Contains(result.Error, "can't record or replay");
    }

    [TestMethod]
    public async Task StartRecording_SendsTheRequest_ClampedAndTrimmed_AndRemembersWhoAsked()
    {
        Harness h = Build();

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO
        {
            Mode = LaserCaptureStopMode.UntilStopped,
            MaxMinutes = 999,
            Note = "  " + new string('x', 300) + "  ",
        });

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(PacketCaptureMode.Recording, result.Data!.Mode);

        (string method, object?[] args) = h.Sent.Single();
        StartPacketRecordingRequestDTO sent = (StartPacketRecordingRequestDTO)args[0]!;

        Assert.AreEqual(ClientHubMethods.StartPacketRecording, method);
        Assert.AreEqual(LaserCaptureStopMode.UntilStopped, sent.Mode);
        Assert.AreEqual(120, sent.MaxMinutes);
        Assert.AreEqual(StartPacketRecordingRequestDTO.MaxNoteLength, sent.Note!.Length);
        Assert.AreEqual(AdminId, h.Store.FindRecordingRequester(h.ClientId, DateTime.UtcNow));
    }

    [TestMethod]
    public async Task AKioskThatRefuses_PassesItsReasonOn()
    {
        Harness h = Build(kiosk: (_, _) => PacketCaptureCommandResultDTO.Refused("This kiosk isn't capturing game packets.", new PacketCaptureStateDTO()));

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, new StartPacketRecordingRequestDTO());

        Assert.AreEqual("This kiosk isn't capturing game packets.", result.Error);
        Assert.IsNull(h.Store.FindRecordingRequester(h.ClientId, DateTime.UtcNow));
    }

    [TestMethod]
    public async Task ASendThatFailsUnexpectedly_EndsTheReplaySession()
    {
        Harness h = Build(kioskThrows: new InvalidOperationException("The connection closed."));
        Guid recordingId = await SeedRecordingAsync(h);

        Result<PacketCaptureStateDTO> result = await h.Service.StartReplayAsync(h.ClientId, recordingId, 1, runAutomation: true);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(h.Store.GetReplayAutomation(h.ClientId));
    }

    [TestMethod]
    public async Task ANullRecordingRequest_IsTreatedAsTheDefaults()
    {
        Harness h = Build();

        Result<PacketCaptureStateDTO> result = await h.Service.StartRecordingAsync(h.ClientId, null!);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(LaserCaptureStopMode.NextGame, ((StartPacketRecordingRequestDTO)h.Sent.Single().Args[0]!).Mode);
    }

    [TestMethod]
    public async Task StartReplay_RefusesASpeedThatIsntOffered()
    {
        Harness h = Build();

        Assert.IsFalse((await h.Service.StartReplayAsync(h.ClientId, Guid.NewGuid(), 3, false)).IsSuccess);
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task StartReplay_RefusesARecordingWhoseFileWasDeleted()
    {
        Harness h = Build();
        Guid recordingId = await SeedRecordingAsync(h, fileActive: false);

        Result<PacketCaptureStateDTO> result = await h.Service.StartReplayAsync(h.ClientId, recordingId, 1, false);

        StringAssert.Contains(result.Error, "isn't available");
        AssertKioskNeverAsked(h);
    }

    [TestMethod]
    public async Task StartReplay_WithAutomation_StartsASessionTaggedWithTheAdmin()
    {
        Harness h = Build();
        Guid recordingId = await SeedRecordingAsync(h);

        Result<PacketCaptureStateDTO> result = await h.Service.StartReplayAsync(h.ClientId, recordingId, 5, runAutomation: true);

        Assert.IsTrue(result.IsSuccess, result.Error);

        StartPacketReplayRequestDTO sent = (StartPacketReplayRequestDTO)h.Sent.Single().Args[0]!;
        Assert.AreEqual(recordingId, sent.RecordingId);
        Assert.AreEqual(5, sent.Speed);
        Assert.AreEqual("Saturday 3pm", sent.Name);

        Assert.AreEqual(new AutomationRunTag(AdminId, "Sam Admin"), h.Store.GetReplayAutomation(h.ClientId));
    }

    [TestMethod]
    public async Task StartReplay_WithoutAutomation_LeavesAutomationOff()
    {
        Harness h = Build();
        Guid recordingId = await SeedRecordingAsync(h);

        await h.Service.StartReplayAsync(h.ClientId, recordingId, 1, runAutomation: false);

        Assert.IsNull(h.Store.GetReplayAutomation(h.ClientId));
    }

    [TestMethod]
    public async Task ARefusedReplay_EndsItsSession()
    {
        Harness h = Build(kiosk: (_, _) => PacketCaptureCommandResultDTO.Refused("A real game is in progress.", new PacketCaptureStateDTO()));
        Guid recordingId = await SeedRecordingAsync(h);

        Result<PacketCaptureStateDTO> result = await h.Service.StartReplayAsync(h.ClientId, recordingId, 1, runAutomation: true);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(h.Store.GetReplayAutomation(h.ClientId));
    }

    [TestMethod]
    public async Task StopReplay_EndsTheSession()
    {
        Harness h = Build();
        h.Store.StartReplaySession(h.ClientId, new AutomationRunTag(AdminId, "Sam Admin"));

        Result<PacketCaptureStateDTO> result = await h.Service.StopReplayAsync(h.ClientId);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(ClientHubMethods.StopPacketReplay, h.Sent.Single().Method);
        Assert.IsNull(h.Store.GetReplayAutomation(h.ClientId));
    }

    [TestMethod]
    public async Task GetRecordings_ListsNewestFirst_LeavingOutDeletedOnes()
    {
        Harness h = Build();
        await SeedRecordingAsync(h, recordedAt: new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc), note: "older");
        await SeedRecordingAsync(h, recordedAt: new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc), note: "newer");
        await SeedRecordingAsync(h, deleted: DateTime.UtcNow, note: "removed");
        await SeedRecordingAsync(h, fileActive: false, note: "file binned");

        Result<List<PacketRecordingView>> result = await h.Service.GetRecordingsAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);
        CollectionAssert.AreEqual(new[] { "newer", "older" }, result.Data!.Select(x => x.Note).ToArray());
        Assert.AreEqual("Sam Admin", result.Data![0].RecordedByName);
        Assert.AreEqual("Arena PC", result.Data[0].ClientName);
        Assert.AreEqual(TimeSpan.FromMinutes(15), result.Data[0].Duration);
    }

    [TestMethod]
    public async Task DeleteRecording_HidesItFromTheList()
    {
        Harness h = Build();
        Guid recordingId = await SeedRecordingAsync(h);

        Assert.IsTrue((await h.Service.DeleteRecordingAsync(recordingId)).IsSuccess);
        Assert.IsEmpty((await h.Service.GetRecordingsAsync()).Data!);

        await using ApplicationDbContext ctx = new(h.Options);
        Assert.IsNotNull((await ctx.PacketRecordings.SingleAsync()).DeleteDate, "Soft-deleted, not removed.");
    }

    [TestMethod]
    public void Sanitise_KeepsTheKiosksReportInBounds()
    {
        PacketCaptureStateDTO clean = PacketCaptureService.Sanitise(new PacketCaptureStateDTO
        {
            Mode = (PacketCaptureMode)99,
            Packets = -5,
            ProgressPercent = 250,
            Speed = 7,
            Name = new string('n', 500),
            LastMessage = new string('m', 900),
        });

        Assert.AreEqual(PacketCaptureMode.Idle, clean.Mode);
        Assert.AreEqual(0, clean.Packets);
        Assert.AreEqual(100, clean.ProgressPercent);
        Assert.AreEqual(0, clean.Speed);
        Assert.AreEqual(StartPacketRecordingRequestDTO.MaxNoteLength, clean.Name!.Length);
        Assert.AreEqual(300, clean.LastMessage!.Length);
    }
}
