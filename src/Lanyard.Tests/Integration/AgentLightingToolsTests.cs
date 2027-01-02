using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentLightingToolsTests : AgentMcpTestBase
{
    private readonly Guid _kiosk = Guid.NewGuid();

    private async Task<McpClient> StartAsync(params string[] roles)
    {
        await KioskTestSupport.RegisterKioskAsync(_factory, _kiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Arena PC");

        return await ConnectAsync((await MakeKeyAsync(await AddUserAsync("lightperson", roles))).Token);
    }

    private static int[] Values(JsonElement levels) => [.. levels.EnumerateArray().Select(x => x.GetProperty("value").GetInt32())];

    [TestMethod]
    public async Task SomeoneWithTheLightsRole_RunsTheDesk()
    {
        await using McpClient client = await StartAsync("CanManageDmxSystems", "CanUseAiAgents");
        StringAssert.Contains((await CallAsync(client, "lanyard_lighting_kiosks")).GetRawText(), "Arena PC");

        JsonElement desk = await CallAsync(client, "lanyard_lighting_set_levels", new { kioskId = _kiosk, levels = new[] { new { channel = 1, value = 200 }, new { channel = 2, value = 50 } } });
        CollectionAssert.AreEqual(new[] { 200, 50 }, Values(desk.GetProperty("levels")));

        desk = await CallAsync(client, "lanyard_lighting_set_output", new { kioskId = _kiosk, blackout = true, grandMaster = 128 });
        Assert.IsTrue(desk.GetProperty("blackout").GetBoolean());
        Assert.AreEqual(128, desk.GetProperty("grandMaster").GetInt32());

        await RefusalAsync(client, "lanyard_lighting_set_levels", new { kioskId = _kiosk, levels = new[] { new { channel = 513, value = 1 } } });
        await RefusalAsync(client, "lanyard_lighting_set_levels", new { kioskId = _kiosk, levels = new[] { new { channel = 1, value = 256 } } });
        await RefusalAsync(client, "lanyard_kiosks_list");
    }

    [TestMethod]
    public async Task EditingAScene_LeavesTheLightsAlone()
    {
        await using McpClient client = await StartAsync("CanManageDmxSystems", "CanUseAiAgents");
        Guid scene = (await CallAsync(client, "lanyard_lighting_scenes_add", new { kioskId = _kiosk, name = "Party" })).GetProperty("id").GetGuid();

        JsonElement step = (await CallAsync(client, "lanyard_lighting_steps_save", new
        {
            sceneId = scene, name = "Red", seconds = 2, fadeSeconds = 0.5, levels = new[] { new { channel = 1, value = 255 }, new { channel = 2, value = 10 } }, replaceLevels = true
        })).GetProperty("steps").EnumerateArray().Last();
        Guid stepId = step.GetProperty("id").GetGuid();
        Assert.AreEqual(2, step.GetProperty("seconds").GetDouble());
        Assert.AreEqual(0, (await CallAsync(client, "lanyard_lighting_get", new { kioskId = _kiosk })).GetProperty("levels").GetArrayLength());

        // Only what is passed changes.
        step = (await CallAsync(client, "lanyard_lighting_steps_save", new { sceneId = scene, stepId, levels = new[] { new { channel = 2, value = 20 } } }))
            .GetProperty("steps").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == stepId);
        Assert.AreEqual("Red", step.GetProperty("name").GetString());
        CollectionAssert.AreEqual(new[] { 255, 20 }, Values(step.GetProperty("levels")));

        // Nothing is saved when any part is wrong.
        int before = (await CallAsync(client, "lanyard_lighting_scenes_get", new { sceneId = scene })).GetProperty("steps").GetArrayLength();
        await RefusalAsync(client, "lanyard_lighting_steps_save", new { sceneId = scene, seconds = 0 });
        await RefusalAsync(client, "lanyard_lighting_steps_save", new { sceneId = scene, stepId = Guid.NewGuid() });
        Assert.AreEqual(before, (await CallAsync(client, "lanyard_lighting_scenes_get", new { sceneId = scene })).GetProperty("steps").GetArrayLength());

        await CallAsync(client, "lanyard_lighting_scenes_update", new { sceneId = scene, momentary = true, keys = new[] { "F" } });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_lighting_play_scene", new { sceneId = scene }), "momentary");
        StringAssert.Contains(await RefusalAsync(client, "lanyard_lighting_play_scene", new { sceneId = scene, holdSeconds = 61 }), "momentary");
        await RefusalAsync(client, "lanyard_lighting_scenes_update", new { sceneId = scene, keys = new[] { "Enter" } });

        await CallAsync(client, "lanyard_lighting_scenes_update", new { sceneId = scene, momentary = false });
        JsonElement desk = await CallAsync(client, "lanyard_lighting_play_scene", new { sceneId = scene });
        Assert.IsTrue(desk.GetProperty("scenes")[0].GetProperty("running").GetBoolean());
        desk = await CallAsync(client, "lanyard_lighting_stop_scenes", new { kioskId = _kiosk });
        Assert.IsFalse(desk.GetProperty("scenes")[0].GetProperty("running").GetBoolean());

        await CallAsync(client, "lanyard_lighting_scenes_delete", new { sceneId = scene });
    }

    [TestMethod]
    public async Task LightingScenesWidget_IsSetUpAndPressed()
    {
        await using McpClient client = await StartAsync("Admin");
        Guid otherKiosk = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, otherKiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Party room PC");

        async Task<Guid> SceneAsync(Guid kiosk, string name, int channel)
        {
            Guid id = (await CallAsync(client, "lanyard_lighting_scenes_add", new { kioskId = kiosk, name })).GetProperty("id").GetGuid();
            await CallAsync(client, "lanyard_lighting_scenes_update", new { sceneId = id, loop = true });
            await CallAsync(client, "lanyard_lighting_steps_save", new { sceneId = id, seconds = 1, levels = new[] { new { channel, value = 200 } }, replaceLevels = true });
            return id;
        }

        Guid house = await SceneAsync(_kiosk, "House", 1);
        Guid party = await SceneAsync(_kiosk, "Party", 1);
        Guid corridor = await SceneAsync(_kiosk, "Corridor", 2);
        Guid elsewhere = await SceneAsync(otherKiosk, "Elsewhere", 1);

        Guid dashboard = (await CallAsync(client, "lanyard_dashboards_create", new { name = "Lights" })).GetProperty("id").GetGuid();
        object Widget(Guid? widgetId, object settings) => new { dashboardId = dashboard, widgetId, type = "LightingScenes", settings };
        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_save_widget", Widget(null, new { clientId = _kiosk, sceneIds = $"{house},{elsewhere}" })), "sceneIds");
        JsonElement saved = (await CallAsync(client, "lanyard_dashboards_save_widget", Widget(null, new { clientId = _kiosk, sceneIds = $"{house},{party},{corridor}", momentarySeconds = 600 }))).GetProperty("widgets")[0];
        Guid widget = saved.GetProperty("id").GetGuid();
        Assert.AreEqual(60, saved.GetProperty("settings").GetProperty("momentarySeconds").GetInt32());
        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_save_widget", new { dashboardId = dashboard, widgetId = widget, settings = new { clientId = otherKiosk } }), "sceneIds");

        async Task<string[]> RunningAsync() =>
            [.. (await CallAsync(client, "lanyard_lighting_get", new { kioskId = _kiosk })).GetProperty("scenes").EnumerateArray()
                .Where(x => x.GetProperty("running").GetBoolean()).Select(x => x.GetProperty("name").GetString()!).Order()];

        // Nobody without a lighting role can press one, though they can see the dashboard.
        await using McpClient staff = await ConnectAsync((await MakeKeyAsync(await AddUserAsync("nolights", "CanUseAiAgents"))).Token);
        await RefusalAsync(staff, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = house });
        await RefusalAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = elsewhere });
        Assert.AreEqual(0, (await RunningAsync()).Length);

        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = house });
        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = corridor });
        CollectionAssert.AreEqual(new[] { "Corridor", "House" }, await RunningAsync());

        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = party });
        CollectionAssert.AreEqual(new[] { "Corridor", "Party" }, await RunningAsync(), "Party shares a light with House, so it takes over from it.");

        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget, sceneId = corridor, on = false });
        CollectionAssert.AreEqual(new[] { "Party" }, await RunningAsync());

        await RefusalAsync(staff, "lanyard_dashboards_press_scene", new { widgetId = widget });
        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = widget });
        Assert.AreEqual(0, (await RunningAsync()).Length);
    }

    [TestMethod]
    public async Task Buttons_ForASceneAndForARule_AreSetUpAndPressed()
    {
        await using McpClient client = await StartAsync("Admin");
        Guid otherKiosk = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, otherKiosk, ApplicationDbContext.SeedPlay2DayCompanyId, "Party room PC");
        Guid scene = (await CallAsync(client, "lanyard_lighting_scenes_add", new { kioskId = _kiosk, name = "Party" })).GetProperty("id").GetGuid();
        await CallAsync(client, "lanyard_lighting_scenes_update", new { sceneId = scene, loop = true });
        await CallAsync(client, "lanyard_lighting_steps_save", new { sceneId = scene, seconds = 1, levels = new[] { new { channel = 1, value = 200 } }, replaceLevels = true });
        Guid dashboard = (await CallAsync(client, "lanyard_dashboards_create", new { name = "Controls" })).GetProperty("id").GetGuid();

        object Button(Guid? widgetId, object settings) => new { dashboardId = dashboard, widgetId, type = "Button", settings };
        async Task<Guid> AddAsync(string action, object settings) =>
            (await CallAsync(client, "lanyard_dashboards_save_widget", Button(null, settings))).GetProperty("widgets").EnumerateArray()
                .Single(x => x.GetProperty("settings").GetProperty("actionType").GetString() == action).GetProperty("id").GetGuid();

        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_save_widget", Button(null, new { actionType = "RunLightingScene", clientId = otherKiosk, dmxSceneId = scene })), "dmxSceneId");
        Guid lights = await AddAsync("RunLightingScene", new { actionType = "RunLightingScene", clientId = _kiosk, dmxSceneId = scene, momentarySeconds = 600 });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_save_widget", Button(lights, new { clientId = otherKiosk })), "dmxSceneId");

        // What a button did before doesn't hold it to that kiosk, but is checked again if it goes back to it.
        Guid changed = await AddAsync("StopProjectionProgram", new { actionType = "StopProjectionProgram", clientId = _kiosk, dmxSceneId = scene });
        await CallAsync(client, "lanyard_dashboards_save_widget", Button(changed, new { clientId = otherKiosk }));
        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_save_widget", Button(changed, new { actionType = "RunLightingScene" })), "dmxSceneId");

        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_press_scene", new { widgetId = lights }), "doesn't do that");

        async Task<bool> IsOnAsync() => (await CallAsync(client, "lanyard_lighting_get", new { kioskId = _kiosk })).GetProperty("scenes")[0].GetProperty("running").GetBoolean();
        await CallAsync(client, "lanyard_dashboards_press_scene", new { widgetId = lights, sceneId = scene });
        Assert.IsTrue(await IsOnAsync());

        Guid rule = (await CallAsync(client, "lanyard_automation_save_rule", new
        {
            name = "Lights off", kioskId = _kiosk, trigger = new { type = "ButtonPress" }, actions = new[] { new { type = "DmxSceneControl", kioskId = _kiosk, operation = "StopAllScenes" } }
        })).GetProperty("id").GetGuid();
        Assert.AreEqual("ButtonPress", (await CallAsync(client, "lanyard_automation_get", new { ruleId = rule })).GetProperty("trigger").GetProperty("type").GetString());
        await RefusalAsync(client, "lanyard_dashboards_save_widget", Button(null, new { actionType = "RunAutomationRule", automationRuleId = Guid.NewGuid() }));
        Guid button = await AddAsync("RunAutomationRule", new { actionType = "RunAutomationRule", automationRuleId = rule });

        await CallAsync(client, "lanyard_automation_set_all_enabled", new { enabled = false });
        StringAssert.Contains(await RefusalAsync(client, "lanyard_dashboards_run_rule_button", new { widgetId = button }), "switched off");
        await CallAsync(client, "lanyard_automation_set_all_enabled", new { enabled = true });

        await using McpClient staff = await ConnectAsync((await MakeKeyAsync(await AddUserAsync("norules", "CanUseAiAgents"))).Token);
        await RefusalAsync(staff, "lanyard_dashboards_run_rule_button", new { widgetId = button });

        // The kiosk isn't connected, which stops a rule's lighting action.
        StringAssert.Contains((await CallAsync(client, "lanyard_dashboards_run_rule_button", new { widgetId = button })).GetProperty("message").GetString(), "didn't work");
        StringAssert.StartsWith((await CallAsync(client, "lanyard_automation_log")).GetProperty("entries")[0].GetProperty("trigger").GetString(), "Button pressed by ");
    }

    [TestMethod]
    public async Task Fixtures_CanBeAddedFromEveryKindOfType()
    {
        await using McpClient client = await StartAsync("Admin");

        Guid type = (await CallAsync(client, "lanyard_lighting_fixture_types_add", new
        {
            manufacturer = "Acme", model = "Beam", modes = new[] { new { name = "2ch", channels = new[] { new { label = "Dimmer", role = "Intensity" }, new { label = "Red", role = "Red" } } } }
        })).GetProperty("modes")[0].GetProperty("modeId").GetGuid();

        JsonElement light = await CallAsync(client, "lanyard_lighting_fixtures_save", new { kioskId = _kiosk, name = "Left", startChannel = 10, modeId = type });
        Assert.AreEqual(11, light.GetProperty("channels")[1].GetProperty("channel").GetInt32());

        await RefusalAsync(client, "lanyard_lighting_fixtures_save", new { kioskId = _kiosk, name = "Right", startChannel = 11, modeId = type });
        light = await CallAsync(client, "lanyard_lighting_fixtures_save", new { kioskId = _kiosk, name = "Right", startChannel = 11, modeId = type, allowOverlap = true });
        Assert.AreEqual("Left", light.GetProperty("overlaps")[0].GetString());

        Assert.IsTrue((await CallAsync(client, "lanyard_lighting_library", new { search = "par" })).GetProperty("fixtures").GetArrayLength() > 0);
        await CallAsync(client, "lanyard_lighting_fixtures_delete", new { fixtureId = light.GetProperty("id").GetGuid() });
        Assert.AreEqual(1, (await CallAsync(client, "lanyard_lighting_fixtures", new { kioskId = _kiosk })).GetArrayLength());
    }

    [TestMethod]
    public async Task AnotherCompanysScenesAndLights_AreRefused()
    {
        await using McpClient client = await StartAsync("Admin");
        int otherCompany = await KioskTestSupport.AddCompanyAsync(_factory, "Other Co");
        Guid theirKiosk = Guid.NewGuid();
        await KioskTestSupport.RegisterKioskAsync(_factory, theirKiosk, otherCompany);
        DmxScene scene = new() { Id = Guid.NewGuid(), CompanyId = otherCompany, ClientId = theirKiosk, Name = "Theirs", CreateByUserId = "x" };
        DmxFixture fixture = new() { Id = Guid.NewGuid(), CompanyId = otherCompany, ClientId = theirKiosk, Name = "Theirs", StartChannel = 1, FixtureModeId = BuiltInDmxFixtureDefinitions.RgbModeId, CreateByUserId = "x" };

        await using (ApplicationDbContext ctx = await _factory.Services.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync())
        {
            ctx.AddRange(scene, fixture);
            await ctx.SaveChangesAsync();
        }

        foreach (string tool in new[] { "scenes_get", "scenes_update", "scenes_delete", "play_scene", "steps_save", "steps_reorder" })
        {
            await RefusalAsync(client, $"lanyard_lighting_{tool}", new { sceneId = scene.Id, stepIds = Array.Empty<Guid>() });
        }

        await RefusalAsync(client, "lanyard_lighting_fixtures_delete", new { fixtureId = fixture.Id });
    }
}
