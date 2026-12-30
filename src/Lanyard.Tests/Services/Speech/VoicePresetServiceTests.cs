using Lanyard.Application.Services;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Speech;

// Presets with the real AudioClipService behind them (a fake voice), so changing a preset really
// speaks its announcements again.
[TestClass]
public class VoicePresetServiceTests
{
    private const string UserId = "user-1";

    private sealed class Setup
    {
        public required DbContextOptions<ApplicationDbContext> Options { get; init; }
        public required VoicePresetService Presets { get; init; }
        public required AudioClipService Clips { get; init; }
        public required Mock<IFileService> Files { get; init; }
        public required FakeSpeechEngine Engine { get; init; }
        public required Company Company { get; init; }
        public required Location Ipswich { get; init; }
        public required Location Norwich { get; init; }

        public LocationScope Admin => new(true, Ipswich.Id, Company.Id, Ipswich.Name);
        public LocationScope IpswichManager => new(false, Ipswich.Id, Company.Id, Ipswich.Name, IsManager: true);
        public LocationScope IpswichStaff => new(false, Ipswich.Id, Company.Id, Ipswich.Name, IsManager: false);
    }

    private static async Task<Setup> SeedAsync()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location ipswich) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        Location norwich = new() { CompanyId = company.Id, Name = "Norwich", IsActive = true };
        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Locations.Add(norwich);
            await ctx.SaveChangesAsync();
        }

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        Mock<IFileService> files = new();
        files.Setup(f => f.UploadFileAsync(It.IsAny<IFormFile>(), null, UserId, It.IsAny<FileUploadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IFormFile file, Guid? _, string _, FileUploadOptions _, CancellationToken _) =>
            {
                FileMetadata metadata = new() { Id = Guid.NewGuid(), CompanyId = company.Id, FileName = file.FileName, FilePath = file.FileName, FileSize = file.Length, IsActive = true };
                using ApplicationDbContext ctx = new(options);
                ctx.FileMetadata.Add(metadata);
                ctx.SaveChanges();
                return Result<FileMetadata>.Ok(metadata);
            });
        files.Setup(f => f.DeleteFileAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result<bool>.Ok(true));

        FakeSpeechEngine engine = new();
        SpeechRenderService speech = new([engine], NullLogger<SpeechRenderService>.Instance);

        AudioClipService clips = new(factory.Object, files.Object, new Mock<IAudioClipPlaybackService>().Object, new Mock<ISecurityService>().Object,
            speech, new SpeechPreviewStore(), NullLogger<AudioClipService>.Instance);

        return new Setup
        {
            Options = options,
            Presets = new VoicePresetService(factory.Object, clips, speech, NullLogger<VoicePresetService>.Instance),
            Clips = clips,
            Files = files,
            Engine = engine,
            Company = company,
            Ipswich = ipswich,
            Norwich = norwich
        };
    }

    private static VoicePresetDetails Arena(int? locationId = null, int pitch = -2) => new("Arena announcer", locationId, "piper-vctk-p254", 0.9, pitch);

    private static Task<Result<AudioClip>> AddAnnouncementAsync(Setup s, Guid? presetId, int? locationId = null, string text = "Red team, two minutes left.") =>
        s.Clips.CreateSpeechAsync(s.Admin, new AudioClipSpeech(text, new SpeechVoiceSettings("piper-cori"), presetId), new AudioClipDetails("Warning", locationId), UserId);

    [TestMethod]
    public async Task Create_FollowsTheClipRules_AdminForEverywhere_ManagerForTheirOwnLocation()
    {
        Setup s = await SeedAsync();

        Assert.IsTrue((await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.IpswichManager, Arena(), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.IpswichManager, Arena(s.Norwich.Id), UserId)).IsSuccess);
        Assert.IsTrue((await s.Presets.CreateAsync(s.IpswichManager, Arena(s.Ipswich.Id), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.IpswichStaff, Arena(s.Ipswich.Id), UserId)).IsSuccess);
    }

    [TestMethod]
    public async Task Create_RefusesAnUnknownVoiceOrSettingsOutOfRange()
    {
        Setup s = await SeedAsync();

        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, new VoicePresetDetails("X", null, "nobody"), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, new VoicePresetDetails("X", null, "piper-cori", Rate: 5), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, new VoicePresetDetails("X", null, "piper-cori", Pitch: -20), UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, new VoicePresetDetails(" ", null, "piper-cori"), UserId)).IsSuccess);
    }

    [TestMethod]
    public async Task AnAnnouncementUsingAPreset_SpeaksWithThePresetsVoice()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;

        Result<AudioClip> clip = await AddAnnouncementAsync(s, preset.Id);

        Assert.IsTrue(clip.IsSuccess, clip.Error);
        Assert.AreEqual(preset.Id, clip.Data!.VoicePresetId);
        Assert.AreEqual("piper-vctk-p254", clip.Data.SpeechVoiceId);
        Assert.AreEqual(-2, clip.Data.SpeechPitch);
        Assert.AreEqual("piper-vctk-p254", s.Engine.Calls.Single().VoiceId);
    }

    [TestMethod]
    public async Task ALocationPreset_CannotBeUsedByAClipThatPlaysElsewhere()
    {
        Setup s = await SeedAsync();
        VoicePreset ipswichOnly = (await s.Presets.CreateAsync(s.Admin, Arena(s.Ipswich.Id), UserId)).Data!;

        Result<AudioClip> everywhere = await AddAnnouncementAsync(s, ipswichOnly.Id, locationId: null);
        Result<AudioClip> norwich = await AddAnnouncementAsync(s, ipswichOnly.Id, locationId: s.Norwich.Id);
        Result<AudioClip> ipswich = await AddAnnouncementAsync(s, ipswichOnly.Id, locationId: s.Ipswich.Id);

        Assert.IsFalse(everywhere.IsSuccess);
        Assert.IsFalse(norwich.IsSuccess);
        Assert.IsTrue(ipswich.IsSuccess, ipswich.Error);
    }

    [TestMethod]
    public async Task Update_ThatChangesTheSound_SpeaksEveryAnnouncementUsingItAgain_ButARenameDoesNot()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;
        AudioClip first = (await AddAnnouncementAsync(s, preset.Id, text: "Red team, two minutes left.")).Data!;
        AudioClip second = (await AddAnnouncementAsync(s, preset.Id, text: "Blue team, one minute left.")).Data!;
        AudioClip other = (await AddAnnouncementAsync(s, presetId: null, text: "Closing soon.")).Data!;

        Assert.IsTrue((await s.Presets.UpdateAsync(s.Admin, preset.Id, Arena() with { Name = "Arena" }, UserId)).IsSuccess);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            Assert.AreEqual(first.FileMetadataId, (await ctx.AudioClips.SingleAsync(x => x.Id == first.Id)).FileMetadataId);
        }

        Result<VoicePreset> deeper = await s.Presets.UpdateAsync(s.Admin, preset.Id, Arena(pitch: -5), UserId);
        Assert.IsTrue(deeper.IsSuccess, deeper.Error);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            AudioClip firstNow = await ctx.AudioClips.SingleAsync(x => x.Id == first.Id);
            AudioClip secondNow = await ctx.AudioClips.SingleAsync(x => x.Id == second.Id);
            AudioClip otherNow = await ctx.AudioClips.SingleAsync(x => x.Id == other.Id);

            Assert.AreNotEqual(first.FileMetadataId, firstNow.FileMetadataId);
            Assert.AreNotEqual(second.FileMetadataId, secondNow.FileMetadataId);
            Assert.AreEqual(-5, firstNow.SpeechPitch);
            Assert.AreEqual(other.FileMetadataId, otherNow.FileMetadataId);
        }

        s.Files.Verify(f => f.DeleteFileAsync(first.FileMetadataId!.Value, It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Update_CannotLimitAPresetToOneLocation_WhileClipsElsewhereUseIt()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;
        await AddAnnouncementAsync(s, preset.Id, locationId: s.Norwich.Id);

        Result<VoicePreset> result = await s.Presets.UpdateAsync(s.Admin, preset.Id, Arena(s.Ipswich.Id), UserId);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task Delete_IsRefusedWhileAnAnnouncementUsesThePreset_AndSoftDeletesOtherwise()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;
        AudioClip clip = (await AddAnnouncementAsync(s, preset.Id)).Data!;

        Result<bool> refused = await s.Presets.DeleteAsync(s.Admin, preset.Id);
        Assert.IsFalse(refused.IsSuccess);
        StringAssert.Contains(refused.Error, "Warning");

        await s.Clips.DeleteAsync(s.Admin, clip.Id);
        Assert.IsTrue((await s.Presets.DeleteAsync(s.Admin, preset.Id)).IsSuccess);

        await using ApplicationDbContext ctx = new(s.Options);
        Assert.IsNotNull((await ctx.VoicePresets.SingleAsync()).DeleteDate);
        Assert.AreEqual(0, (await s.Presets.ListAsync(s.Admin)).Data!.Count);
    }

    [TestMethod]
    public async Task List_ShowsHowManyAnnouncementsUseEachPreset_AndHidesOtherLocationsFromAManager()
    {
        Setup s = await SeedAsync();
        VoicePreset everywhere = (await s.Presets.CreateAsync(s.Admin, Arena() with { Name = "Everywhere" }, UserId)).Data!;
        await s.Presets.CreateAsync(s.Admin, Arena(s.Norwich.Id) with { Name = "Norwich only" }, UserId);
        await AddAnnouncementAsync(s, everywhere.Id);

        List<VoicePresetSummary> managerView = (await s.Presets.ListAsync(s.IpswichManager)).Data!;
        List<VoicePresetSummary> adminView = (await s.Presets.ListAsync(s.Admin)).Data!;

        Assert.AreEqual("Everywhere", managerView.Single().Preset.Name);
        Assert.AreEqual(1, managerView.Single().UsedBy);
        Assert.AreEqual(2, adminView.Count);
    }

    [TestMethod]
    public async Task Update_WithNoChange_StillFinishesAnnouncementsLeftWithTheOldSound()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;
        AudioClip clip = (await AddAnnouncementAsync(s, preset.Id)).Data!;

        // As if an earlier re-speak failed: the preset is deeper but the clip still has the old sound.
        await using (ApplicationDbContext ctx = new(s.Options))
        {
            VoicePreset stored = await ctx.VoicePresets.SingleAsync();
            stored.Pitch = -6;
            await ctx.SaveChangesAsync();
        }

        Result<VoicePreset> saved = await s.Presets.UpdateAsync(s.Admin, preset.Id, Arena(pitch: -6), UserId);

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        await using ApplicationDbContext check = new(s.Options);
        AudioClip now = await check.AudioClips.SingleAsync(x => x.Id == clip.Id);
        Assert.AreEqual(-6, now.SpeechPitch);
        Assert.AreNotEqual(clip.FileMetadataId, now.FileMetadataId);
    }

    [TestMethod]
    public async Task Preview_CannotUseAnotherLocationsPreset()
    {
        Setup s = await SeedAsync();
        VoicePreset norwichOnly = (await s.Presets.CreateAsync(s.Admin, Arena(s.Norwich.Id), UserId)).Data!;
        VoicePreset everywhere = (await s.Presets.CreateAsync(s.Admin, Arena() with { Name = "Everywhere" }, UserId)).Data!;

        Result<Guid> blocked = await s.Clips.PreviewSpeechAsync(s.IpswichManager, new AudioClipSpeech("Hello", new SpeechVoiceSettings("piper-cori"), norwichOnly.Id), UserId);
        Result<Guid> allowed = await s.Clips.PreviewSpeechAsync(s.IpswichManager, new AudioClipSpeech("Hello", new SpeechVoiceSettings("piper-cori"), everywhere.Id), UserId);

        Assert.IsFalse(blocked.IsSuccess);
        Assert.IsTrue(allowed.IsSuccess, allowed.Error);
    }

    [TestMethod]
    public async Task MovingAnAnnouncement_ThatUsesALocationPreset_ToAnotherLocation_IsRefused()
    {
        Setup s = await SeedAsync();
        VoicePreset ipswichOnly = (await s.Presets.CreateAsync(s.Admin, Arena(s.Ipswich.Id), UserId)).Data!;
        AudioClip clip = (await AddAnnouncementAsync(s, ipswichOnly.Id, locationId: s.Ipswich.Id)).Data!;

        Result<AudioClip> moved = await s.Clips.UpdateAsync(s.Admin, clip.Id, new AudioClipDetails("Warning", s.Norwich.Id));

        Assert.IsFalse(moved.IsSuccess);
    }

    [TestMethod]
    public async Task RerenderForPreset_IsRefusedForSomeoneWhoCannotManageThePreset()
    {
        Setup s = await SeedAsync();
        VoicePreset norwichOnly = (await s.Presets.CreateAsync(s.Admin, Arena(s.Norwich.Id), UserId)).Data!;

        Result<int> result = await s.Clips.RerenderForPresetAsync(s.IpswichManager, norwichOnly.Id, UserId);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task ChangingAPresetsEffect_SpeaksItsAnnouncementsAgain()
    {
        Setup s = await SeedAsync();
        VoicePreset preset = (await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).Data!;
        AudioClip clip = (await AddAnnouncementAsync(s, preset.Id)).Data!;

        Result<VoicePreset> echoed = await s.Presets.UpdateAsync(s.Admin, preset.Id, Arena() with { Effects = [Lanyard.Shared.Audio.SpeechEffect.ArenaEcho] }, UserId);

        Assert.IsTrue(echoed.IsSuccess, echoed.Error);
        Assert.AreEqual("[\"ArenaEcho\"]", echoed.Data!.EffectsJson);

        await using ApplicationDbContext ctx = new(s.Options);
        AudioClip now = await ctx.AudioClips.SingleAsync(x => x.Id == clip.Id);
        Assert.AreNotEqual(clip.FileMetadataId, now.FileMetadataId);
        Assert.IsTrue(now.DurationSeconds > clip.DurationSeconds);
    }

    [TestMethod]
    public async Task Create_RefusesMoreThanOneEffect_AnUnknownEffect_OrAVoiceThatIsNotInstalled()
    {
        Setup s = await SeedAsync();

        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, Arena() with { Effects = [Lanyard.Shared.Audio.SpeechEffect.Radio, Lanyard.Shared.Audio.SpeechEffect.Robot] }, UserId)).IsSuccess);
        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, Arena() with { Effects = [(Lanyard.Shared.Audio.SpeechEffect)42] }, UserId)).IsSuccess);

        s.Engine.Installed = false;
        Assert.IsFalse((await s.Presets.CreateAsync(s.Admin, Arena(), UserId)).IsSuccess);
    }

    [TestMethod]
    public async Task AnAnnouncementWithItsOwnVoice_IsNeverGivenEffects()
    {
        Setup s = await SeedAsync();

        Result<AudioClip> clip = await s.Clips.CreateSpeechAsync(s.Admin,
            new AudioClipSpeech("Hello there.", new SpeechVoiceSettings("piper-cori", Effects: [Lanyard.Shared.Audio.SpeechEffect.ArenaEcho])),
            new AudioClipDetails("Hello", null), UserId);
        Result<AudioClip> plain = await s.Clips.CreateSpeechAsync(s.Admin,
            new AudioClipSpeech("Hello there.", new SpeechVoiceSettings("piper-cori")),
            new AudioClipDetails("Hello again", null), UserId);

        Assert.AreEqual(plain.Data!.SpeechRenderKey, clip.Data!.SpeechRenderKey);
    }
}

