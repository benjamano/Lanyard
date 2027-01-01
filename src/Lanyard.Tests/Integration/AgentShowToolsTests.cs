using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentShowToolsTests : AgentMcpTestBase
{
    private static object Text(string text, Guid? id = null) => new { id, slot = 0, kind = "Text", settings = new { text } };

    private async Task<McpClient> StartAsync(params string[] roles) => await ConnectAsync((await MakeKeyAsync(await AddUserAsync("showperson", roles))).Token);

    [TestMethod]
    public async Task AManager_MakesChangesAndPublishesAShow()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents");
        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Birthday" })).GetProperty("id").GetGuid();

        object[] scenes =
        [
            new { name = "Hello", seconds = 5.5, layers = new[] { Text("Hi") }, onlyWhen = new object[] { new { type = "DaysOfWeek", days = new[] { "Saturday" } }, new { type = "DuringOpeningHours", locationId = Ipswich } } },
            new { name = "Bye", layout = "SplitLeftRight", layers = new object[] { Text("Bye"), new { slot = 1, kind = "Clock", settings = new { format = "TimeWithSeconds" } } } }
        ];
        JsonElement saved = (await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes })).GetProperty("scenes");
        Assert.AreEqual(2, saved.GetArrayLength());
        Assert.AreEqual(5.5, saved[0].GetProperty("seconds").GetDouble());
        Assert.AreEqual("Saturday", saved[0].GetProperty("onlyWhen")[0].GetProperty("days")[0].GetString());
        Assert.AreEqual("TimeWithSeconds", saved[1].GetProperty("layers")[1].GetProperty("settings").GetProperty("format").GetString());

        // What get gives can be sent straight back, and keeps its ids.
        JsonElement again = (await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = saved })).GetProperty("scenes");
        Assert.AreEqual(saved.GetRawText(), again.GetRawText());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_get", new { showId = show, published = true }), "never been published");
        Assert.IsFalse((await CallAsync(client, "lanyard_shows_publish", new { showId = show })).GetProperty("unpublishedChanges").GetBoolean());

        await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = new[] { new { layers = new[] { Text("Changed") } } } });
        Assert.AreEqual(2, (await CallAsync(client, "lanyard_shows_get", new { showId = show, published = true })).GetProperty("scenes").GetArrayLength());
        Assert.AreEqual(2, (await CallAsync(client, "lanyard_shows_discard_changes", new { showId = show })).GetProperty("scenes").GetArrayLength());

        await CallAsync(client, "lanyard_shows_delete", new { showId = show });
        await RefusalAsync(client, "lanyard_shows_get", new { showId = show });
    }

    [TestMethod]
    public async Task ScenesThatPointAtOtherCompaniesOrUnknownSettings_AreRefused()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents");
        Guid theirs = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, theirs, await KioskTestSupport.AddCompanyAsync(_factory, "Other Co"));
        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Checks" })).GetProperty("id").GetGuid();

        async Task<string> SaveAsync(object scene) => await RefusalAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = new[] { scene } });

        StringAssert.Contains(await SaveAsync(new { layers = new[] { new { slot = 0, kind = "Text", settings = new { txt = "Hi" } } } }), "txt");
        StringAssert.Contains(await SaveAsync(new { layers = new[] { new { slot = 0, kind = "Camera", settings = new { videoDevice = $"{theirs}+Camera" } } } }), "no camera");
        StringAssert.Contains(await SaveAsync(new { layers = new[] { new { slot = 0, kind = "Image", settings = new { fileId = Guid.NewGuid() } } } }), "isn't in your files");
        StringAssert.Contains(await SaveAsync(new { layers = new[] { Text("Hi") }, onlyWhen = new[] { new { type = "ClientGameStatus", kioskId = theirs } } }), "no kiosk");
        StringAssert.Contains(await SaveAsync(new { layers = new[] { Text("Hi") }, onlyWhen = new[] { new { type = "DuringOpeningHours", locationId = 987654 } } }), "locations");
        StringAssert.Contains(await SaveAsync(new { layers = new[] { Text("Hi") }, advance = "GameEvent", waitForGame = new { @event = "GameStarts", kioskId = theirs } }), "laser kiosk");
    }

    [TestMethod]
    public async Task AScenesCues_AreSavedAndTried_AndWhatTheyUseIsntDeletedByAccident()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents", "CanManageDmxSystems");
        (Guid kiosk, Guid dmxScene, Guid clip) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await KioskTestSupport.RegisterKioskAsync(_factory, kiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Arena PC");

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            ctx.DmxScenes.Add(new DmxScene { Id = dmxScene, CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, ClientId = kiosk, Name = "Red wash", IsActive = true, CreateByUserId = "user" });
            ctx.AudioClips.Add(new AudioClip { Id = clip, CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, Name = "Horn" });
            await ctx.SaveChangesAsync();
        }

        JsonElement options = await CallAsync(client, "lanyard_shows_cue_options");
        JsonElement lights = options.GetProperty("dmxScenes").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == dmxScene);
        Assert.AreEqual(kiosk, lights.GetProperty("kioskId").GetGuid());

        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Birthday" })).GetProperty("id").GetGuid();
        object[] cues =
        [
            new { kind = "Lights", kioskId = kiosk, itemId = dmxScene, runs = "ForSeconds", seconds = 8 },
            new { kind = "Clip", itemId = clip },
            new { kind = "Music", pauseMusic = true },
        ];
        JsonElement saved = (await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = new[] { new { layers = new[] { Text("Hi") }, cues } } })).GetProperty("scenes");
        JsonElement[] given = [.. saved[0].GetProperty("cues").EnumerateArray()];
        CollectionAssert.AreEqual(new[] { "Lights", "Clip", "Music" }, given.Select(x => x.GetProperty("kind").GetString()).ToArray());
        Assert.AreEqual(8, given[0].GetProperty("seconds").GetInt32());

        JsonElement again = (await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = saved })).GetProperty("scenes");
        Assert.AreEqual(saved.GetRawText(), again.GetRawText());

        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_test_cue", new { showId = show, cueId = given[0].GetProperty("id").GetGuid() }), "Arena PC is offline");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_test_cue", new { showId = show, cueId = given[1].GetProperty("id").GetGuid() }), "No screen is playing this show");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_test_cue", new { showId = show, cueId = Guid.NewGuid() }), "no such cue");

        StringAssert.Contains(await RefusalAsync(client, "lanyard_lighting_scenes_delete", new { sceneId = dmxScene }), "Birthday");
        await CallAsync(client, "lanyard_lighting_scenes_delete", new { sceneId = dmxScene, evenIfUsed = true });
    }

    [TestMethod]
    public async Task AnotherCompanysShowsAndScreens_StayHidden()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents");
        Guid theirKiosk = Guid.NewGuid();
        int otherCompany = await KioskTestSupport.AddCompanyAsync(_factory, "Other Co");
        await KioskTestSupport.RegisterKioskAsync(_factory, theirKiosk, otherCompany, "Their PC");
        Guid theirShow = Guid.NewGuid();

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = theirShow, CompanyId = otherCompany, Name = "Their show", IsActive = true });
            await ctx.SaveChangesAsync();
        }

        Assert.IsFalse((await CallAsync(client, "lanyard_shows_list")).GetRawText().Contains("Their show"));
        Assert.IsFalse((await CallAsync(client, "lanyard_shows_playing")).GetRawText().Contains("Their PC"));

        foreach (string tool in new[] { "get", "rename", "publish", "discard_changes", "delete" })
        {
            await RefusalAsync(client, $"lanyard_shows_{tool}", new { showId = theirShow, name = "Mine" });
        }

        Guid mine = (await CallAsync(client, "lanyard_shows_add", new { name = "Mine" })).GetProperty("id").GetGuid();
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_play", new { showId = mine, kioskId = theirKiosk }), "There is no kiosk with that id.");
    }

    [TestMethod]
    public async Task Playing_NeedsAPublishedShowAndARealDisplay()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents");
        Guid kiosk = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, kiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Arena PC");

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            ctx.ClientAvailableScreens.Add(new ClientAvailableScreen { Id = Guid.NewGuid(), ClientId = kiosk, Name = "TV", Width = 1920, Height = 1080, Index = 0, IsActive = true });
            await ctx.SaveChangesAsync();
        }

        // It has a screen, although nothing is set up on it.
        JsonElement listed = (await CallAsync(client, "lanyard_shows_playing")).GetProperty("kiosks").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == kiosk);
        Assert.AreEqual("TV", listed.GetProperty("displays")[0].GetProperty("name").GetString());

        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Birthday" })).GetProperty("id").GetGuid();
        await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = new[] { new { layers = new[] { Text("Hi") } } } });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_play", new { showId = show, kioskId = kiosk }), "never been published");
        await CallAsync(client, "lanyard_shows_publish", new { showId = show });

        // The kiosk would use its first screen instead.
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_play", new { showId = show, kioskId = kiosk, display = 1 }), "no such display");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_control", new { kioskId = kiosk, action = "Stop", display = 1 }), "no such display");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_play", new { showId = show, kioskId = kiosk }), "isn't connected");

        // Stop says so when the screen couldn't be told to close.
        await RefusalAsync(client, "lanyard_shows_control", new { kioskId = kiosk, action = "Stop" });
    }

    [TestMethod]
    public async Task ACopiedLayerThatKeepsItsId_IsRefused()
    {
        await using McpClient client = await StartAsync("Manager", "CanUseAiAgents");
        Guid show = (await CallAsync(client, "lanyard_shows_add", new { name = "Copies" })).GetProperty("id").GetGuid();
        JsonElement scene = (await CallAsync(client, "lanyard_shows_save_scenes", new { showId = show, scenes = new[] { new { layers = new[] { Text("Hi") } } } })).GetProperty("scenes")[0];
        Guid layer = scene.GetProperty("layers")[0].GetProperty("id").GetGuid();

        object[] copied = [Text("Hi", layer), new { id = layer, slot = 1, kind = "Text", settings = new { text = "Hi" } }];
        StringAssert.Contains(await RefusalAsync(client, "lanyard_shows_save_scenes", new
        {
            showId = show, scenes = new[] { new { id = scene.GetProperty("id").GetGuid(), layout = "SplitLeftRight", layers = copied } }
        }), "Two layers");
    }

    [TestMethod]
    public async Task SomeoneWithNeitherRole_IsRefused()
    {
        await using McpClient client = await StartAsync("Staff", "CanUseAiAgents");

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_shows_") || x.Name.StartsWith("lanyard_laser_")));
        await RefusalAsync(client, "lanyard_shows_list");
        await RefusalAsync(client, "lanyard_laser_games");
    }
}
