using System.Text.Json;
using Lanyard.Application.Services.Agents;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentClipToolsTests : AgentSoundTestBase
{
    [TestInitialize]
    public Task TurnOnClips() => SetFeatureAsync(CompanyFeature.AudioClips, Ipswich, true);

    private Task SetKioskVersionAsync(Guid kioskId, string version) => WithDbAsync(async (ctx, _) =>
    {
        (await ctx.Clients.SingleAsync(x => x.Id == kioskId)).ReportedClientVersion = version;
        await ctx.SaveChangesAsync();
    });

    private static object Upload(int? locationId = null, bool everyLocation = false) =>
        new { fileName = "Closing.wav", contentBase64 = Convert.ToBase64String(SilentWav()), locationId, everyLocation };

    [TestMethod]
    public async Task Clips_AreUploadedChangedPlayedAndDeleted()
    {
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        await using McpClient client = await ConnectAsAsync("agentmanager", "Manager");

        JsonElement clip = await CallAsync(client, "lanyard_clips_upload", Upload());
        Guid id = clip.GetProperty("clipId").GetGuid();
        Assert.AreEqual("Closing", clip.GetProperty("name").GetString());
        Assert.AreEqual(Ipswich, clip.GetProperty("locationId").GetInt32());
        Assert.AreEqual(20, clip.GetProperty("musicDipsToPercent").GetInt32());

        JsonElement changed = await CallAsync(client, "lanyard_clips_update", new { clipId = id, volume = 70, musicDipsToPercent = 5 });
        Assert.AreEqual("Closing", changed.GetProperty("name").GetString());
        Assert.AreEqual(70, changed.GetProperty("volume").GetInt32());
        Assert.AreEqual(20, (await CallAsync(client, "lanyard_clips_update", new { clipId = id, usualDip = true })).GetProperty("musicDipsToPercent").GetInt32());
        await RefusalAsync(client, "lanyard_clips_update", new { clipId = id, words = "Not an announcement" });

        JsonElement ready = (await CallAsync(client, "lanyard_clips_kiosks")).GetProperty("kiosks")[0];
        Assert.IsTrue(ready.GetProperty("ready").GetBoolean(), ready.ToString());
        JsonElement played = await CallAsync(client, "lanyard_clips_play", new { clipId = id, kioskIds = new[] { kiosk.Id } });
        Assert.AreEqual("Sent", played.GetProperty("kiosks")[0].GetProperty("status").GetString(), played.ToString());
        Assert.AreEqual("Closing", (await CallAsync(client, "lanyard_clips_recent")).GetProperty("plays")[0].GetProperty("clip").GetString());
        // This kiosk never says it stopped, so the tool mustn't claim it did.
        Assert.IsFalse((await CallAsync(client, "lanyard_clips_stop", new { kioskId = kiosk.Id })).GetProperty("stopped").GetBoolean());

        await CallAsync(client, "lanyard_clip_schedules_save", new { name = "Lunch", clipId = id, when = "AtTime", time = "12:00" });
        await CallAsync(client, "lanyard_clips_remove", new { clipId = id });
        JsonElement orphan = (await CallAsync(client, "lanyard_clip_schedules_list")).GetProperty("schedules")[0];
        Assert.IsTrue(orphan.GetProperty("clipDeleted").GetBoolean());
        Assert.AreEqual(0, orphan.GetProperty("nextPlays").GetArrayLength());
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_clips_list")).GetProperty("clips").GetArrayLength());
    }

    [TestMethod]
    public async Task Clips_StayAtYourLocationAndCompany()
    {
        await using TestKiosk elsewhere = await AddOnlineKioskAsync(Wisbech);
        Guid theirKiosk = await AddOtherCompanyKioskAsync();
        int otherCompany = await KioskTestSupport.AddCompanyAsync(_factory, "Elsewhere");
        int theirLocation = 0;
        Guid theirClip = Guid.NewGuid();
        await WithDbAsync(async (ctx, _) =>
        {
            Location location = new() { Name = "Theirs", CompanyId = otherCompany, IsActive = true, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow };
            ctx.Locations.Add(location);
            ctx.AudioClips.Add(new AudioClip { Id = theirClip, CompanyId = otherCompany, Name = "Theirs", CreateDate = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            theirLocation = location.Id;
        });

        await using McpClient manager = await ConnectAsAsync("agentmanager", "Manager");
        Guid id = (await CallAsync(manager, "lanyard_clips_upload", Upload())).GetProperty("clipId").GetGuid();
        await RefusalAsync(manager, "lanyard_clips_upload", Upload(Wisbech));
        await RefusalAsync(manager, "lanyard_clips_upload", Upload(everyLocation: true));
        await RefusalAsync(manager, "lanyard_clips_play", new { clipId = id, kioskIds = new[] { elsewhere.Id } });
        await RefusalAsync(manager, "lanyard_clips_stop", new { kioskId = elsewhere.Id });
        await RefusalAsync(manager, "lanyard_announce", new { words = "Hello", kioskIds = new[] { elsewhere.Id } });

        // The clip service only checks that a location is active, so the tool has to stop these.
        await using McpClient admin = await ConnectAsAsync("agentadmin", "Admin");
        await RefusalAsync(admin, "lanyard_clips_upload", Upload(theirLocation));
        await RefusalAsync(admin, "lanyard_clips_update", new { clipId = id, locationId = theirLocation });
        await RefusalAsync(admin, "lanyard_clip_schedules_save", new { name = "Theirs", clipId = id, when = "AtTime", time = "12:00", locationId = theirLocation });
        await RefusalAsync(admin, "lanyard_voices_save_preset", new { name = "Theirs", voiceId = SpeechVoiceCatalogue.DefaultVoiceId, locationId = theirLocation });
        await RefusalAsync(admin, "lanyard_clips_play", new { clipId = id, kioskIds = new[] { theirKiosk } });
        await RefusalAsync(admin, "lanyard_clips_remove", new { clipId = theirClip });
        await RefusalAsync(admin, "lanyard_clips_add_from_file", new { fileId = Guid.NewGuid(), name = "Nothing" });
        Assert.AreEqual(1, (await CallAsync(admin, "lanyard_clips_list")).GetProperty("clips").GetArrayLength());
    }

    [TestMethod]
    public async Task PlayRole_CanPlayAndAnnounceButNotManage()
    {
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        await using McpClient client = await ConnectAsAsync("agentplayer", AudioClipRoles.CanPlayAudioClips);

        await RefusalAsync(client, "lanyard_clips_upload", Upload());
        await RefusalAsync(client, "lanyard_clips_add_announcement", new { words = "Hello" });
        await RefusalAsync(client, "lanyard_clip_schedules_list");
        await RefusalAsync(client, "lanyard_voices_preview", new { words = "Hello" });

        await SetKioskVersionAsync(kiosk.Id, "1.0.45");
        JsonElement old = (await CallAsync(client, "lanyard_clips_kiosks")).GetProperty("kiosks")[0];
        Assert.IsTrue(old.GetProperty("ready").GetBoolean());
        Assert.IsFalse(old.GetProperty("readyForAnnouncements").GetBoolean());
        await SetKioskVersionAsync(kiosk.Id, SpeechAnnouncementRules.MinimumLiveClientVersion);

        JsonElement said = await CallAsync(client, "lanyard_announce", new { words = "Time for pizza", kioskIds = new[] { kiosk.Id } });
        Assert.AreEqual("Sent", said.GetProperty("kiosks")[0].GetProperty("status").GetString(), said.ToString());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_announce", new { words = "Again", kioskIds = new[] { kiosk.Id } }), "moment");
        Assert.AreEqual("Time for pizza", (await CallAsync(client, "lanyard_clips_recent")).GetProperty("plays")[0].GetProperty("words").GetString());

        // Switched off for the location: the tools go, as the pages do.
        await SetFeatureAsync(CompanyFeature.AudioClips, Ipswich, false);
        await RefusalAsync(client, "lanyard_announce", new { words = "Hello", kioskIds = new[] { kiosk.Id } });
    }

    [TestMethod]
    public async Task Announcements_UsePresetsAndKeepWhatIsntPassed()
    {
        string userId = await AddUserAsync("agentmanager", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId)).Token);

        JsonElement preset = await CallAsync(client, "lanyard_voices_save_preset", new { name = "Arena", voiceId = SpeechVoiceCatalogue.DefaultVoiceId, speed = 0.9, effect = "ArenaEcho" });
        Guid presetId = preset.GetProperty("voicePresetId").GetGuid();
        JsonElement renamed = await CallAsync(client, "lanyard_voices_save_preset", new { voicePresetId = presetId, name = "Arena voice" });
        Assert.AreEqual("ArenaEcho", renamed.GetProperty("effect").GetString());
        Assert.AreEqual(0.9, renamed.GetProperty("speed").GetDouble());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_clips_add_announcement", new { words = "Welcome {party.child-name}" }), "instead");
        JsonElement clip = await CallAsync(client, "lanyard_clips_add_announcement", new { words = "Welcome {party.child-name}", wordsInstead = "Welcome", voicePresetId = presetId });
        Guid clipId = clip.GetProperty("clipId").GetGuid();
        Assert.AreEqual("Welcome", clip.GetProperty("name").GetString());

        JsonElement reworded = await CallAsync(client, "lanyard_clips_update", new { clipId, words = "Hello {party.child-name}" });
        Assert.AreEqual("Welcome", reworded.GetProperty("wordsInstead").GetString());
        Assert.AreEqual("Arena voice", reworded.GetProperty("voicePreset").GetString());
        await RefusalAsync(client, "lanyard_clips_update", new { clipId, speed = 1.2 });
        await RefusalAsync(client, "lanyard_voices_remove_preset", new { voicePresetId = presetId });

        JsonElement ownVoice = await CallAsync(client, "lanyard_clips_update", new { clipId, voiceId = SpeechVoiceCatalogue.DefaultVoiceId, speed = 1.2 });
        Assert.AreEqual(1.2, ownVoice.GetProperty("speed").GetDouble());
        await CallAsync(client, "lanyard_voices_remove_preset", new { voicePresetId = presetId });

        string link = (await CallAsync(client, "lanyard_voices_preview", new { words = "Hello", effect = "Robot" })).GetProperty("link").GetString()!;
        Assert.IsNotNull(_factory.Services.GetRequiredService<ISpeechPreviewStore>().Get(Guid.Parse(link.Split('/')[^1]), userId));
    }

    [TestMethod]
    public async Task ClipSchedules_AreSavedChangedAndDeleted()
    {
        await using McpClient client = await ConnectAsAsync("agentmanager", "Manager");
        Guid clipId = (await CallAsync(client, "lanyard_clips_upload", Upload())).GetProperty("clipId").GetGuid();

        JsonElement added = await CallAsync(client, "lanyard_clip_schedules_save", new { name = "Lunch", clipId, when = "AtTime", time = "12:00" });
        Guid scheduleId = added.GetProperty("scheduleId").GetGuid();
        Assert.AreEqual(7, added.GetProperty("days").GetArrayLength());
        Assert.AreEqual(3, added.GetProperty("nextPlays").GetArrayLength());

        JsonElement changed = await CallAsync(client, "lanyard_clip_schedules_save", new { scheduleId, when = "BeforeClosing", minutes = 15, days = new[] { "Saturday" } });
        Assert.AreEqual("Lunch", changed.GetProperty("name").GetString());
        Assert.AreEqual(15, changed.GetProperty("minutes").GetInt32());
        Assert.IsFalse(changed.GetProperty("locationHasOpeningHours").GetBoolean());

        Assert.IsFalse((await CallAsync(client, "lanyard_clip_schedules_set_enabled", new { scheduleId, enabled = false })).GetProperty("on").GetBoolean());
        await RefusalAsync(client, "lanyard_clip_schedules_save", new { scheduleId, locationId = Wisbech });
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_clip_schedules_remove", new { scheduleId })).GetProperty("schedules").GetArrayLength());
    }
}
