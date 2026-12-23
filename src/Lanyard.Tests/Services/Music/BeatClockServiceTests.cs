using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Music;

[TestClass]
public class BeatClockServiceTests
{
    private static async Task<(BeatClockService Service, Mock<IMusicPlayerService> Player)> SetupAsync(params Song[] songs)
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Songs.AddRange(songs);
            await ctx.SaveChangesAsync();
        }

        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        Mock<IMusicPlayerService> player = new();
        BeatClockService service = new(player.Object, factory.Object, new MemoryCache(new MemoryCacheOptions()), NullLogger<BeatClockService>.Instance);
        return (service, player);
    }

    private static Song NewSong(double? bpm, double? offset, BpmAnalysisStatus status) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Song",
        AlbumName = "Album",
        FilePath = "x.mp3",
        IsActive = true,
        CreateDate = DateTime.UtcNow,
        Bpm = bpm,
        FirstBeatOffsetSeconds = offset,
        BpmAnalysisStatus = status
    };

    [TestMethod]
    public async Task GetBeatInfo_ReturnsTheLoadedSongsTempoAndOffset()
    {
        Song song = NewSong(128, 0.25, BpmAnalysisStatus.Analyzed);
        (BeatClockService service, Mock<IMusicPlayerService> player) = await SetupAsync(song);
        Guid clientId = Guid.NewGuid();
        player.Setup(p => p.GetCurrentSong(clientId)).Returns(song);

        SongBeatDetails? info = await service.GetBeatInfoAsync(clientId);

        Assert.IsNotNull(info);
        Assert.AreEqual(128, info.Bpm);
        Assert.AreEqual(0.25, info.FirstBeatOffsetSeconds);
        Assert.AreEqual(BpmAnalysisStatus.Analyzed, info.Status);
    }

    [TestMethod]
    public async Task GetBeatInfo_HasNoTempo_ForASongNotYetAnalysed_AndNothing_WithNoSong()
    {
        Song song = NewSong(null, null, BpmAnalysisStatus.NotAnalyzed);
        (BeatClockService service, Mock<IMusicPlayerService> player) = await SetupAsync(song);
        Guid withSong = Guid.NewGuid();
        player.Setup(p => p.GetCurrentSong(withSong)).Returns(song);

        SongBeatDetails? info = await service.GetBeatInfoAsync(withSong);

        Assert.IsNotNull(info);
        Assert.IsNull(info.Bpm);
        Assert.AreEqual(BpmAnalysisStatus.NotAnalyzed, info.Status);
        Assert.IsNull(await service.GetBeatInfoAsync(Guid.NewGuid()));
    }
}
