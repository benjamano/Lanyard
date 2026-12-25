using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentMusicToolsTests : AgentSoundTestBase
{
    [TestMethod]
    public async Task Music_PlaysQueuesAndChangesOnAKiosk()
    {
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        Guid[] songs = [await AddSongAsync("First"), await AddSongAsync("Second"), await AddSongAsync("Third")];
        Guid playlist = await AddPlaylistAsync("Party hits", songs[..2]);
        await using McpClient client = await ConnectAsAsync("agentdj", MusicRoles.CanControlMusic);

        JsonElement listed = (await CallAsync(client, "lanyard_music_kiosks")).GetProperty("kiosks").EnumerateArray().Single(x => x.GetProperty("kioskId").GetGuid() == kiosk.Id);
        Assert.IsTrue(listed.GetProperty("online").GetBoolean());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_music_play", new { kioskId = kiosk.Id }), "nothing");
        JsonElement playing = await CallAsync(client, "lanyard_music_play", new { kioskId = kiosk.Id, playlistId = playlist });
        Assert.AreEqual("First", playing.GetProperty("song").GetProperty("name").GetString());
        Assert.AreEqual("Party hits", playing.GetProperty("playlist").GetString());
        await kiosk.WasToldAsync($"LoadPlaylist of 2 from {playlist}");
        await kiosk.WasToldAsync("Play");

        JsonElement added = await CallAsync(client, "lanyard_music_queue_add", new { kioskId = kiosk.Id, songId = songs[2] });
        Assert.IsFalse(added.GetProperty("playingNow").GetBoolean());
        JsonElement next = added.GetProperty("player").GetProperty("upNext")[0];
        Assert.AreEqual("Third", next.GetProperty("name").GetString());
        Assert.AreEqual(1, next.GetProperty("queuePlace").GetInt32());

        JsonElement removed = await CallAsync(client, "lanyard_music_queue_change", new { kioskId = kiosk.Id, songId = songs[2], queuePlace = 1 });
        Assert.IsFalse(removed.GetProperty("upNext").EnumerateArray().Any(x => x.GetProperty("name").GetString() == "Third"));

        JsonElement set = await CallAsync(client, "lanyard_music_set", new { kioskId = kiosk.Id, volume = 35, shuffle = true, repeat = "all", equaliserPreset = "warm", treble = 1 });
        Assert.AreEqual(35, set.GetProperty("volume").GetInt32());
        Assert.IsTrue(set.GetProperty("shuffle").GetBoolean());
        Assert.AreEqual("All", set.GetProperty("repeat").GetString());
        Assert.AreEqual(1, set.GetProperty("equaliser").GetProperty("treble").GetInt32());
        await kiosk.WasToldAsync("SetVolume 35");

        // Nothing is changed when any part of a request is wrong.
        await RefusalAsync(client, "lanyard_music_set", new { kioskId = kiosk.Id, shuffle = false, volume = 101 });
        Assert.IsTrue((await CallAsync(client, "lanyard_music_get", new { kioskId = kiosk.Id })).GetProperty("shuffle").GetBoolean());

        await CallAsync(client, "lanyard_music_control", new { kioskId = kiosk.Id, action = "pause" });
        await kiosk.WasToldAsync("Pause");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_music_resume_schedule", new { kioskId = kiosk.Id }), "schedule");
    }

    // The player sees every company, so nothing but the tool stops an id from another one.
    [TestMethod]
    public async Task Music_RefusesOtherCompaniesOfflineKiosksAndOldSongs()
    {
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        int otherCompany = await KioskTestSupport.AddCompanyAsync(_factory, "Elsewhere");
        Guid theirSong = await AddSongAsync("Theirs", otherCompany);
        Guid theirPlaylist = await AddPlaylistAsync("Theirs", [theirSong], otherCompany);
        Guid mine = await AddSongAsync("Mine");
        Guid gone = await AddSongAsync("Gone", active: false);
        Guid theirKiosk = await AddOtherCompanyKioskAsync();
        Guid offline = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, offline, name: "Asleep");

        await using McpClient client = await ConnectAsAsync("agentadmin", "Admin");

        foreach (string tool in new[] { "lanyard_music_get", "lanyard_music_play", "lanyard_music_resume_schedule", "lanyard_music_saved_songs" })
        {
            StringAssert.Contains(await RefusalAsync(client, tool, new { kioskId = theirKiosk }), "no such kiosk");
        }

        await RefusalAsync(client, "lanyard_music_set", new { kioskId = theirKiosk, volume = 10 });
        await RefusalAsync(client, "lanyard_music_control", new { kioskId = theirKiosk, action = "Pause" });
        await RefusalAsync(client, "lanyard_music_queue_add", new { kioskId = theirKiosk, songId = mine });
        await RefusalAsync(client, "lanyard_music_play", new { kioskId = kiosk.Id, playlistId = theirPlaylist });
        await RefusalAsync(client, "lanyard_music_play", new { kioskId = kiosk.Id, songId = theirSong });
        await RefusalAsync(client, "lanyard_music_queue_add", new { kioskId = kiosk.Id, songId = theirSong });
        await RefusalAsync(client, "lanyard_music_queue_add", new { kioskId = kiosk.Id, songId = gone });
        await RefusalAsync(client, "lanyard_playlists_get", new { playlistId = theirPlaylist });
        await RefusalAsync(client, "lanyard_playlists_remove", new { playlistId = theirPlaylist });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_music_play", new { kioskId = offline, songId = mine }), "offline");
        Assert.IsFalse(kiosk.Told.Any(x => x.StartsWith("Load", StringComparison.Ordinal)), string.Join(", ", kiosk.Told));

        Assert.AreEqual(1, (await CallAsync(client, "lanyard_songs_search")).GetProperty("total").GetInt32());
    }

    [TestMethod]
    public async Task SavedSongs_AsksTheKioskAndIsForAdminsOnly()
    {
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        Guid song = await AddSongAsync("Saved one");
        kiosk.Connection.On("GetCachedSongs", () => kiosk.Connection.SendAsync("ReceiveCachedSongs", Result<IEnumerable<CachedSongDTO>>.Ok([new CachedSongDTO { Id = song }])));

        await using McpClient admin = await ConnectAsAsync("agentadmin", "Admin");
        JsonElement saved = await CallAsync(admin, "lanyard_music_saved_songs", new { kioskId = kiosk.Id });
        Assert.AreEqual(song, saved.GetProperty("songs")[0].GetProperty("songId").GetGuid());

        await using McpClient manager = await ConnectAsAsync("agentmanager", "Manager");
        await RefusalAsync(manager, "lanyard_music_saved_songs", new { kioskId = kiosk.Id });
    }

    [TestMethod]
    public async Task Playlists_AreMadeFilledReorderedAndDeleted()
    {
        Guid[] songs = [await AddSongAsync("First"), await AddSongAsync("Second")];
        Guid theirs = await AddSongAsync("Theirs", await KioskTestSupport.AddCompanyAsync(_factory, "Elsewhere"));
        await using McpClient client = await ConnectAsAsync("agentcurator", MusicRoles.CanManagePlaylists);

        Guid id = (await CallAsync(client, "lanyard_playlists_add", new { name = "Teens", description = "Loud" })).GetProperty("playlistId").GetGuid();
        JsonElement added = await CallAsync(client, "lanyard_playlists_add_songs", new { playlistId = id, songIds = new[] { songs[0], songs[1], theirs } });
        Assert.AreEqual(2, added.GetProperty("added").GetArrayLength());
        Assert.AreEqual(theirs, added.GetProperty("notAdded")[0].GetProperty("songId").GetGuid());
        Assert.AreEqual(1, (await CallAsync(client, "lanyard_playlists_add_songs", new { playlistId = id, songIds = new[] { songs[0] } })).GetProperty("alreadyThere").GetArrayLength());

        JsonElement moved = await CallAsync(client, "lanyard_playlists_change_song", new { playlistId = id, songId = songs[1], moveTo = 1 });
        CollectionAssert.AreEqual(new[] { "Second", "First" }, moved.GetProperty("songs").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToArray());
        Assert.AreEqual(1, (await CallAsync(client, "lanyard_playlists_change_song", new { playlistId = id, songId = songs[1] })).GetProperty("songs").GetArrayLength());

        JsonElement renamed = await CallAsync(client, "lanyard_playlists_update", new { playlistId = id, name = "Teen night" });
        Assert.AreEqual("Teen night", renamed.GetProperty("name").GetString());
        Assert.AreEqual("Loud", renamed.GetProperty("description").GetString());

        Assert.AreEqual(0, (await CallAsync(client, "lanyard_playlists_remove", new { playlistId = id })).GetProperty("playlists").GetArrayLength());
    }

    // As on the Music page: anyone there can look at playlists, only some can change them.
    [TestMethod]
    public async Task Playlists_CantBeChangedWithoutTheRole()
    {
        Guid playlist = await AddPlaylistAsync("Hits", [await AddSongAsync("First")]);
        await using McpClient client = await ConnectAsAsync("agentmanager", "Manager");

        Assert.AreEqual(1, (await CallAsync(client, "lanyard_playlists_list")).GetProperty("playlists").GetArrayLength());
        await RefusalAsync(client, "lanyard_playlists_add", new { name = "Nope" });
        await RefusalAsync(client, "lanyard_playlists_remove", new { playlistId = playlist });
        await WithDbAsync(async (ctx, _) => Assert.IsNull((await ctx.Playlists.SingleAsync(x => x.Id == playlist)).DeleteDate));
    }

    [TestMethod]
    public async Task MusicSchedule_IsBuiltAndTurnedOn_OnlyAtYourOwnLocation()
    {
        Guid playlist = await AddPlaylistAsync("Morning", [await AddSongAsync("First")]);
        await using McpClient client = await ConnectAsAsync("agentmanager", "Manager");

        JsonElement schedule = await CallAsync(client, "lanyard_music_schedule_save_part", new
        {
            name = "Mornings", startTime = "09:00", endTime = "12:00", days = new[] { "Monday", "tuesday" }, playlistId = playlist, volume = 40
        });
        JsonElement part = schedule.GetProperty("parts")[0];
        Guid partId = part.GetProperty("partId").GetGuid();
        CollectionAssert.AreEqual(new[] { "Monday", "Tuesday" }, part.GetProperty("days").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.IsFalse(schedule.GetProperty("on").GetBoolean());

        JsonElement changed = (await CallAsync(client, "lanyard_music_schedule_save_part", new { partId, endTime = "13:00" })).GetProperty("parts")[0];
        Assert.AreEqual("09:00", changed.GetProperty("startTime").GetString());
        Assert.AreEqual("13:00", changed.GetProperty("endTime").GetString());
        Assert.AreEqual(40, changed.GetProperty("volume").GetInt32());
        Assert.AreEqual("Morning", changed.GetProperty("playlist").GetString());

        JsonElement off = (await CallAsync(client, "lanyard_music_schedule_save_part", new { partId, musicOff = true })).GetProperty("parts")[0];
        Assert.IsTrue(off.GetProperty("musicOff").GetBoolean());

        Assert.IsTrue((await CallAsync(client, "lanyard_music_schedule_set_enabled", new { enabled = true })).GetProperty("on").GetBoolean());
        await RefusalAsync(client, "lanyard_music_schedule_get", new { locationId = Wisbech });
        await RefusalAsync(client, "lanyard_music_schedule_set_enabled", new { enabled = true, locationId = Wisbech });
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_music_schedule_remove_part", new { partId })).GetProperty("parts").GetArrayLength());

        // A change by hand holds the schedule off, and the answer says so straight away.
        await CallAsync(client, "lanyard_music_schedule_save_part", new { name = "Evenings", startTime = "18:00", endTime = "21:00", playlistId = playlist });
        await using TestKiosk kiosk = await AddOnlineKioskAsync();
        JsonElement paused = await CallAsync(client, "lanyard_music_control", new { kioskId = kiosk.Id, action = "Pause" });
        Assert.AreEqual(JsonValueKind.String, paused.GetProperty("schedule").GetProperty("changedByHandUntil").ValueKind, paused.ToString());

        await using McpClient dj = await ConnectAsAsync("agentdj", MusicRoles.CanControlMusic);
        await RefusalAsync(dj, "lanyard_music_schedule_get");
    }
}
