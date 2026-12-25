using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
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
    public async Task SomeoneWithNeitherRole_IsRefused()
    {
        await using McpClient client = await StartAsync("Staff", "CanUseAiAgents");

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_shows_") || x.Name.StartsWith("lanyard_laser_")));
        await RefusalAsync(client, "lanyard_shows_list");
        await RefusalAsync(client, "lanyard_laser_games");
    }
}
