using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.SignalR;

[TestClass]
public class SignalRControlHubDamagedSongTests
{
    private readonly Guid _clientId = Guid.NewGuid();
    private readonly Song _playing = new() { Id = Guid.NewGuid(), Name = "Walking on Sunshine", AlbumName = "", FilePath = "" };

    [TestMethod]
    public async Task SongCouldNotBePlayed_TellsTheKioskWhichSongItWas()
    {
        Assert.AreEqual("Walking on Sunshine", await BuildHub().SongCouldNotBePlayed(_playing.Id));
    }

    // Somebody chose another song meanwhile, so naming that one would send staff to the wrong file.
    [TestMethod]
    public async Task SongCouldNotBePlayed_NeverNamesAnotherSong()
    {
        Assert.IsNull(await BuildHub().SongCouldNotBePlayed(Guid.NewGuid()));
    }

    private SignalRControlHub BuildHub()
    {
        Mock<IClientService> clients = new();
        clients.Setup(x => x.GetClientIdFromConnectionIdAsync("kiosk")).ReturnsAsync(Result<Guid>.Ok(_clientId));

        Mock<IMusicPlayerService> music = new();
        music.Setup(x => x.GetCurrentSong(_clientId)).Returns(_playing);

        Mock<HubCallerContext> context = new();
        context.SetupGet(x => x.ConnectionId).Returns("kiosk");

        return new SignalRControlHub(
            NullLogger<SignalRControlHub>.Instance,
            music.Object,
            clients.Object,
            new LaserGameStatusStore(),
            new SignalRProjectionControlHubEvents(Mock.Of<IServiceScopeFactory>()),
            null!,
            Mock.Of<IDmxClientService>(),
            Mock.Of<IClientZoneScoreboardService>(),
            Mock.Of<IVideoStreamTokenService>(),
            Mock.Of<IGameResultService>(),
            Mock.Of<IKioskMediaTokenService>(),
            new KioskConnectionRegistry(),
            Mock.Of<IKioskHealthService>(),
            Mock.Of<IAudioClipPlaybackService>(),
            new KioskFleetEventBus(),
            Mock.Of<ILaserGameStatusIngestService>(),
            new PacketCaptureStore(TimeProvider.System),
            Mock.Of<IKioskEventLog>())
        {
            Context = context.Object
        };
    }
}
