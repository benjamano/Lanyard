using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Speech;

[TestClass]
public class LiveAnnouncementServiceTests
{
    private sealed class Setup
    {
        public required LiveAnnouncementService Service { get; init; }
        public required Mock<IAudioClipPlaybackService> Playback { get; init; }
        public required Mock<ISecurityService> Security { get; init; }
        public required Location Ipswich { get; init; }
        public required Guid IpswichKiosk { get; init; }
        public required Guid NorwichKiosk { get; init; }
        public required LocationScope Manager { get; init; }
        public required LocationScope Staff { get; init; }
        public required LocationScope Admin { get; init; }
        public required string UserId { get; init; }
        public required string OtherUserId { get; init; }
    }

    private static async Task<Setup> SeedAsync()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location ipswich) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        Location norwich = new() { CompanyId = company.Id, Name = "Norwich", IsActive = true };
        Guid ipswichKiosk = Guid.NewGuid(), norwichKiosk = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Locations.Add(norwich);
            await ctx.SaveChangesAsync();
            ctx.Clients.AddRange(
                new Client { Id = ipswichKiosk, CompanyId = company.Id, Name = "Arena", LocationId = ipswich.Id },
                new Client { Id = norwichKiosk, CompanyId = company.Id, Name = "Bar", LocationId = norwich.Id });
            await ctx.SaveChangesAsync();
        }

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        Mock<IAudioClipPlaybackService> playback = new();
        playback.Setup(p => p.PlayLiveAsync(It.IsAny<LiveAnnouncementRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((LiveAnnouncementRequest r, CancellationToken _) => Result<List<AudioClipKioskOutcome>>.Ok(
                r.ClientIds.Select(id => new AudioClipKioskOutcome(id, "Kiosk", Lanyard.Infrastructure.Enum.AudioClipPlayStatus.Sent, null, Guid.NewGuid())).ToList()));

        Mock<ISecurityService> security = new();
        SpeechRenderService speech = new([new FakeSpeechEngine()], NullLogger<SpeechRenderService>.Instance);

        return new Setup
        {
            Service = new LiveAnnouncementService(factory.Object, playback.Object, speech, security.Object, TimeProvider.System, NullLogger<LiveAnnouncementService>.Instance),
            Playback = playback,
            Security = security,
            Ipswich = ipswich,
            IpswichKiosk = ipswichKiosk,
            NorwichKiosk = norwichKiosk,
            Manager = new LocationScope(false, ipswich.Id, company.Id, ipswich.Name, IsManager: true),
            Staff = new LocationScope(false, ipswich.Id, company.Id, ipswich.Name, IsManager: false),
            Admin = new LocationScope(true, ipswich.Id, company.Id, ipswich.Name),
            UserId = Guid.NewGuid().ToString("N"),
            OtherUserId = Guid.NewGuid().ToString("N")
        };
    }

    private static LiveAnnouncement Say(string text, params Guid[] kiosks) => new(text, new SpeechVoiceSettings("piper-cori"), null, kiosks);

    [TestMethod]
    public async Task AManager_SpeaksAtTheirOwnLocation_AndTheWordsGoWithThePlay()
    {
        Setup s = await SeedAsync();

        Result<List<AudioClipKioskOutcome>> result = await s.Service.SpeakNowAsync(s.Manager, Say("  The blue car\nhas its lights on. ", s.IpswichKiosk), s.UserId);

        Assert.IsTrue(result.IsSuccess, result.Error);
        s.Playback.Verify(p => p.PlayLiveAsync(
            It.Is<LiveAnnouncementRequest>(r => r.Text == "The blue car has its lights on."),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task OnlyKiosksAtYourLocation_UnlessYouAreAnAdmin()
    {
        Setup s = await SeedAsync();

        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Manager, Say("Hello", s.NorwichKiosk), s.UserId)).IsSuccess);
        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Admin, Say("Hello", s.NorwichKiosk), s.OtherUserId)).IsSuccess);
    }

    [TestMethod]
    public async Task StaffNeedTheCanPlayAudioClipsRole()
    {
        Setup s = await SeedAsync();

        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Staff, Say("Hello", s.IpswichKiosk), s.UserId)).IsSuccess);

        s.Security.Setup(x => x.IsCurrentUserInRoleAsync(AudioClipRoles.CanPlayAudioClips)).ReturnsAsync(true);
        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Staff, Say("Hello", s.IpswichKiosk), s.UserId)).IsSuccess);
    }

    [TestMethod]
    public async Task OneAnnouncementEveryFewSeconds_PerPerson()
    {
        Setup s = await SeedAsync();

        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Manager, Say("First", s.IpswichKiosk), s.UserId)).IsSuccess);
        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Manager, Say("Second", s.IpswichKiosk), s.UserId)).IsSuccess);
        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Manager, Say("Someone else", s.IpswichKiosk), s.OtherUserId)).IsSuccess);
    }

    [TestMethod]
    public async Task RefusesLiveParts_TooManyWords_AndNoKiosks()
    {
        Setup s = await SeedAsync();

        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Manager, Say("{party.child-name}'s party", s.IpswichKiosk), s.UserId)).IsSuccess);
        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Manager, Say(new string('a', LiveAnnouncementService.MaxLength + 1), s.IpswichKiosk), s.OtherUserId)).IsSuccess);
        Assert.IsFalse((await s.Service.SpeakNowAsync(s.Manager, Say("Hello"), Guid.NewGuid().ToString("N"))).IsSuccess);
        s.Playback.Verify(p => p.PlayLiveAsync(It.IsAny<LiveAnnouncementRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task NothingSpoken_DoesNotUseUpTheWait()
    {
        Setup s = await SeedAsync();
        s.Playback.Setup(p => p.PlayLiveAsync(It.IsAny<LiveAnnouncementRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<List<AudioClipKioskOutcome>>.Ok([new AudioClipKioskOutcome(s.IpswichKiosk, "Arena", Lanyard.Infrastructure.Enum.AudioClipPlayStatus.Offline, "Kiosk isn't connected.", Guid.NewGuid())]));

        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Manager, Say("First", s.IpswichKiosk), s.UserId)).IsSuccess);
        Assert.IsTrue((await s.Service.SpeakNowAsync(s.Manager, Say("Again, to a kiosk that's back", s.IpswichKiosk), s.UserId)).IsSuccess,
            "The first reached nobody, so the second isn't held up.");
    }
}
