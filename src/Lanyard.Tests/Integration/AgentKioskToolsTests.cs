using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentKioskToolsTests : AgentMcpTestBase
{
    private readonly Guid _kiosk = Guid.NewGuid();
    private readonly Guid _theirs = Guid.NewGuid();

    private async Task<McpClient> StartAsync(string userName, params string[] roles)
    {
        await KioskTestSupport.RegisterKioskAsync(_factory, _kiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Arena PC");
        await KioskTestSupport.RegisterKioskAsync(_factory, _theirs, await KioskTestSupport.AddCompanyAsync(_factory, "Other Co"), "Their PC");

        return await ConnectAsync((await MakeKeyAsync(await AddUserAsync(userName, roles))).Token);
    }

    [TestMethod]
    public async Task AnAdmin_SeesAndChangesTheirOwnKiosks()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        string list = (await CallAsync(client, "lanyard_kiosks_list")).GetRawText();
        StringAssert.Contains(list, "Arena PC");
        StringAssert.Contains(list, "\"hasLaserTag\":false");
        Assert.IsFalse(list.Contains("Their PC"));

        JsonElement changed = await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, name = "Reception", locationId = Ipswich, bassDb = 4 });
        Assert.AreEqual(0, changed.GetProperty("notSaved").GetArrayLength());

        JsonElement settings = (await CallAsync(client, "lanyard_kiosks_get", new { kioskId = _kiosk })).GetProperty("settings");
        Assert.AreEqual("Reception", settings.GetProperty("name").GetString());
        Assert.AreEqual(Ipswich, settings.GetProperty("locationId").GetInt32());
        Assert.AreEqual(4, settings.GetProperty("equaliser").GetProperty("bassDb").GetInt32());

        // Only what was passed changed.
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, partyRoom = "Jungle" });
        settings = (await CallAsync(client, "lanyard_kiosks_get", new { kioskId = _kiosk })).GetProperty("settings");
        Assert.AreEqual("Reception", settings.GetProperty("name").GetString());
        Assert.AreEqual("Jungle", settings.GetProperty("partyRoom").GetString());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, name = "X", musicCacheMb = 1 }), "Nothing was saved");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = 987654 }), "locationId");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, restartTime = "04:00" }), "autoRestart");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, laserBoxIp = "nonsense" }), "laserBoxIp");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_restart", new { kioskId = _kiosk }), "not currently connected");
    }

    [TestMethod]
    public async Task AnotherCompanysKiosk_IsRefusedByEveryTool()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        foreach ((string tool, object args) in new (string, object)[]
        {
            ("lanyard_kiosks_get", new { kioskId = _theirs }),
            ("lanyard_kiosks_update", new { kioskId = _theirs, name = "Mine now" }),
            ("lanyard_kiosks_restart", new { kioskId = _theirs }),
            ("lanyard_kiosks_update_now", new { kioskId = _theirs }),
            ("lanyard_kiosks_identify_screens", new { kioskId = _theirs }),
            ("lanyard_kiosks_offline_content", new { kioskId = _theirs }),
            ("lanyard_kiosks_renew_credential", new { kioskId = _theirs }),
            ("lanyard_kiosks_revoke", new { kioskId = _theirs }),
            ("lanyard_kiosks_log", new { kioskId = _theirs }),
            ("lanyard_kiosks_screenshots", new { kioskId = _theirs }),
            ("lanyard_kiosks_self_test", new { kioskId = _theirs }),
            ("lanyard_kiosks_self_test_history", new { kioskId = _theirs }),
            ("lanyard_kiosk_screens_list", new { kioskId = _theirs }),
            ("lanyard_kiosk_screens_add", new { kioskId = _theirs, display = 0, showId = Guid.NewGuid() }),
            ("lanyard_captures_list", new { kioskId = _theirs }),
            ("lanyard_captures_record", new { kioskId = _theirs }),
            ("lanyard_captures_replay", new { kioskId = _theirs, recordingId = Guid.NewGuid() }),
            ("lanyard_captures_stop", new { kioskId = _theirs }),
            ("lanyard_laser_guns_list", new { kioskId = _theirs }),
            ("lanyard_laser_guns_name", new { kioskId = _theirs, guns = new[] { new { gun = 1, name = "Fox" } } }),
            ("lanyard_laser_games", new { kioskId = _theirs }),
            ("lanyard_laser_leaderboard", new { kioskId = _theirs }),
            ("lanyard_shows_control", new { kioskId = _theirs, action = "Stop" }),
            ("lanyard_lighting_get", new { kioskId = _theirs }),
            ("lanyard_lighting_set_levels", new { kioskId = _theirs, levels = new[] { new { channel = 1, value = 255 } } }),
            ("lanyard_lighting_set_output", new { kioskId = _theirs, blackout = true }),
            ("lanyard_lighting_stop_scenes", new { kioskId = _theirs }),
            ("lanyard_lighting_scenes_add", new { kioskId = _theirs, name = "Mine" }),
            ("lanyard_lighting_fixtures", new { kioskId = _theirs }),
            ("lanyard_lighting_fixtures_save", new { kioskId = _theirs, name = "Mine", startChannel = 1, modeId = Guid.NewGuid() })
        })
        {
            StringAssert.Contains(await RefusalAsync(client, tool, args), "There is no kiosk with that id.", tool);
        }
    }

    [TestMethod]
    public async Task AManager_IsNotOfferedTheAdminTools()
    {
        await using McpClient client = await StartAsync("kioskmanager", "Manager", "CanUseAiAgents");
        HashSet<string> tools = [.. (await client.ListToolsAsync()).Select(x => x.Name)];

        Assert.IsTrue(tools.Contains("lanyard_shows_list"));
        Assert.IsFalse(tools.Any(x => x.StartsWith("lanyard_kiosks_") || x.StartsWith("lanyard_kiosk_screens_") || x.StartsWith("lanyard_captures_")
            || x.StartsWith("lanyard_lighting_") || x.StartsWith("lanyard_releases_") || x.StartsWith("lanyard_laser_guns_")), string.Join(", ", tools));
        await RefusalAsync(client, "lanyard_kiosks_list");
        await RefusalAsync(client, "lanyard_kiosks_restart", new { kioskId = _kiosk });
        await RefusalAsync(client, "lanyard_releases_list");
    }

    [TestMethod]
    public async Task Releases_AreForPlatformAdminsOnly()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_releases_")));
        await RefusalAsync(client, "lanyard_releases_promote", new { version = "1.0.0" });
    }

    [TestMethod]
    public async Task Restart_ReachesTheConnectedKiosk()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        Guid id = Guid.NewGuid();
        string token = await KioskTestSupport.RegisterKioskWithCredentialAsync(_factory, id, ApplicationDbContext.SeedPlay2DayCompanyId);
        ClientRestartType? asked = null;

        await using HubConnection kiosk = KioskTestSupport.CreateCredentialConnection(_factory, token, id);
        kiosk.On<ClientRestartType, bool>("RestartClient", type =>
        {
            asked = type;
            return true;
        });
        await kiosk.StartAsync();

        // The kiosk counts as connected a moment after its connection is saved.
        for (int attempt = 0; attempt < 50 && !(await CallAsync(client, "lanyard_kiosks_list")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id).GetProperty("connected").GetBoolean(); attempt++)
        {
            await Task.Delay(100);
        }

        await CallAsync(client, "lanyard_kiosks_restart", new { kioskId = id, wholePc = true });
        Assert.AreEqual(ClientRestartType.Computer, asked);
    }

    [TestMethod]
    public async Task Screens_CanBeSetUpScheduledAndRemoved()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.ClientAvailableScreens.Add(new ClientAvailableScreen { Id = Guid.NewGuid(), ClientId = _kiosk, Name = "TV", Width = 1920, Height = 1080, Index = 1, IsActive = true });
            await ctx.SaveChangesAsync();
        });

        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Welcome" })).GetProperty("id").GetGuid();
        object[] scenes = [new { layers = new[] { new { slot = 0, kind = "Text", settings = new { text = "Hello" } } } }];
        await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes });

        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 0, showId = show }), "no screen");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 1, showId = Guid.NewGuid() }), "no show");

        JsonElement added = await CallAsync(client, "lanyard_kiosk_screens_add", new { kioskId = _kiosk, display = 1, showId = show });
        Guid screen = added.GetProperty("screenId").GetGuid();
        Assert.AreEqual(1920, added.GetProperty("width").GetInt32());

        // Staff sign-in is off until it's asked for, and needs a location.
        object before = new { kioskId = _kiosk, staffSignIn = true, screensBeforeSignIn = new[] { new { display = 1, beforeSignIn = "HideEverything" } } };
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", before), "location");
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = Ipswich });
        JsonElement signIn = (await CallAsync(client, "lanyard_kiosks_update", before)).GetProperty("settings").GetProperty("staffSignIn");
        Assert.IsTrue(signIn.GetProperty("on").GetBoolean());
        Assert.AreEqual("HideEverything", signIn.GetProperty("screens")[0].GetProperty("beforeSignIn").GetString());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, signOutAfterMinutes = 3 }), "signOutAfterMinutes");
        JsonElement chosen = (await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = new[] { new { display = 1, beforeSignIn = "ChosenWidgets" } } })).GetProperty("settings").GetProperty("staffSignIn");
        Assert.AreEqual("ChosenWidgets", chosen.GetProperty("screens")[0].GetProperty("beforeSignIn").GetString());

        object[] noInput = [new { display = 1, beforeSignIn = "HideEverything", hasTouchscreenOrMouse = false }];
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = noInput }), "signInWithQr");
        signIn = (await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, screensBeforeSignIn = noInput, signInWithQr = true })).GetProperty("settings").GetProperty("staffSignIn");
        Assert.IsTrue(signIn.GetProperty("withQr").GetBoolean());
        Assert.IsFalse(signIn.GetProperty("screens")[0].GetProperty("hasTouchscreenOrMouse").GetBoolean());
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, staffSignIn = false });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, signOutAfterMinutes = 5 }), "staffSignIn");

        object[] times = [new { showId = show, days = new[] { "Monday", "Weekends" }, start = "09:00", end = "17:30" }];
        StringAssert.Contains(await RefusalAsync(client, "lanyard_kiosk_screens_set_schedule", new { screenId = screen, times }), "published");
        await CallAsync(client, "lanyard_shows_publish", new { showId = show });

        JsonElement time = (await CallAsync(client, "lanyard_kiosk_screens_set_schedule", new { screenId = screen, times })).GetProperty("schedule")[0];
        Assert.AreEqual("17:30", time.GetProperty("end").GetString());
        CollectionAssert.AreEquivalent(new[] { "Sunday", "Monday", "Saturday" }, time.GetProperty("days").EnumerateArray().Select(x => x.GetString()).ToArray());

        await CallAsync(client, "lanyard_kiosk_screens_remove", new { screenId = screen });
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_kiosk_screens_list", new { kioskId = _kiosk })).GetProperty("setUp").GetArrayLength());
    }

    [TestMethod]
    public async Task GunNames_AreKeptForTheKiosksLocation()
    {
        await using McpClient client = await StartAsync("kioskadmin", "Admin");
        await CallAsync(client, "lanyard_kiosks_update", new { kioskId = _kiosk, locationId = Ipswich });

        await CallAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new object[] { new { gun = 3, name = "Fox" }, new { gun = 4, name = "Bear" } } });
        await CallAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new[] { new { gun = 4, name = "" } } });

        JsonElement guns = (await CallAsync(client, "lanyard_laser_guns_list", new { kioskId = _kiosk })).GetProperty("guns");
        Assert.AreEqual(1, guns.GetArrayLength());
        Assert.AreEqual("Fox", guns[0].GetProperty("name").GetString());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_laser_guns_name", new { kioskId = _kiosk, guns = new[] { new { gun = 5, name = "Fox" } } }), "Same name".ToLowerInvariant());
    }
}
