using System.Reflection;
using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Mcp;
using Lanyard.Mcp.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentDashboardToolsTests : AgentWorkTestBase
{
    [TestMethod]
    public async Task Manager_BuildsADashboard_WithOnlyTheirOwnKiosks()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        Client ours = new() { Name = "Arena PC", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, LocationId = Ipswich };
        Client theirs = new() { Name = "Their PC", CompanyId = company, LocationId = location };
        Dashboard other = new() { Name = "Theirs", CompanyId = company, IsActive = true };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.AddRange(ours, theirs, other);
            await ctx.SaveChangesAsync();
        });

        (string managerId, McpClient manager) = await SignInAsync("dashmanager", "Manager");
        await using McpClient _m = manager;
        Guid dashboard = Id(await CallAsync(manager, "lanyard_dashboards_create", new { name = "Front desk" }));

        object Music(Guid kiosk) => new { dashboardId = dashboard, type = nameof(WidgetType.MusicUpNext), settings = new { clientId = kiosk } };
        await RefusalAsync(manager, "lanyard_dashboards_save_widget", Music(theirs.Id));
        JsonElement saved = Items(await CallAsync(manager, "lanyard_dashboards_save_widget", Music(ours.Id)), "widgets").Single();
        Guid widget = Id(saved);
        Assert.AreEqual(ours.Id, saved.GetProperty("settings").GetProperty("clientId").GetGuid());

        // Changing the title leaves the settings alone.
        saved = Items(await CallAsync(manager, "lanyard_dashboards_save_widget", new { dashboardId = dashboard, widgetId = widget, title = "Music" }), "widgets").Single();
        Assert.AreEqual(widget, Id(saved));
        Assert.AreEqual("Music", saved.GetProperty("title").GetString());
        Assert.AreEqual(ours.Id, saved.GetProperty("settings").GetProperty("clientId").GetGuid());

        Assert.AreEqual("SignedIn", saved.GetProperty("onSignInKiosks").GetString());
        saved = Items(await CallAsync(manager, "lanyard_dashboards_save_widget", new { dashboardId = dashboard, widgetId = widget, onSignInKiosks = "Always", usableBeforeSignIn = true }), "widgets").Single();
        Assert.AreEqual("Always", saved.GetProperty("onSignInKiosks").GetString());
        Assert.IsTrue(saved.GetProperty("usableBeforeSignIn").GetBoolean());

        StringAssert.Contains(await RefusalAsync(manager, "lanyard_dashboards_save_widget", new { dashboardId = dashboard, widgetId = widget, settings = new { nonsense = 1 } }), "nonsense");
        await RefusalAsync(manager, "lanyard_dashboards_get", new { dashboardId = other.Id });
        await RefusalAsync(manager, "lanyard_dashboards_delete", new { dashboardId = other.Id });
        await RefusalAsync(manager, "lanyard_home_screen_set", new { show = other.Id.ToString() });

        await CallAsync(manager, "lanyard_home_screen_set", new { show = dashboard.ToString() });
        Assert.AreEqual(dashboard, Id(await CallAsync(manager, "lanyard_home_screen_get"), "dashboardId"));

        await CallAsync(manager, "lanyard_dashboards_remove_widget", new { dashboardId = dashboard, widgetId = widget });
        Assert.AreEqual(0, Items(await CallAsync(manager, "lanyard_dashboards_get", new { dashboardId = dashboard }), "widgets").Length);
    }

    [TestMethod]
    public async Task EveryWidgetType_CanBeAddedAndReadBack()
    {
        (_, McpClient admin) = await SignInAsync("dashadmin", "Admin");
        await using McpClient _a = admin;

        foreach (CompanyFeature feature in Enum.GetValues<CompanyFeature>())
        {
            await TurnOnAsync(feature);
        }

        Guid dashboard = Id(await CallAsync(admin, "lanyard_dashboards_create", new { name = "Everything" }));
        JsonElement[] types = Items(await CallAsync(admin, "lanyard_dashboards_widget_types"), "types");

        foreach (string type in types.Select(x => x.GetProperty("type").GetString()!))
        {
            await CallAsync(admin, "lanyard_dashboards_save_widget", new { dashboardId = dashboard, type });
        }

        Assert.AreEqual(types.Length, Items(await CallAsync(admin, "lanyard_dashboards_get", new { dashboardId = dashboard }), "widgets").Length);
    }

    [TestMethod]
    public async Task Staff_CanLookButNotChange()
    {
        Dashboard ours = new() { Name = "Front desk", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, IsActive = true };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Dashboards.Add(ours);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient staff) = await SignInAsync("dashstaff", "Staff");
        await using McpClient _s = staff;
        await CallAsync(staff, "lanyard_dashboards_get", new { dashboardId = ours.Id });
        await RefusalAsync(staff, "lanyard_dashboards_create", new { name = "Mine" });
        await RefusalAsync(staff, "lanyard_dashboards_delete", new { dashboardId = ours.Id });
        await RefusalAsync(staff, "lanyard_dashboards_set_everyones_home_screen", new { dashboardId = ours.Id });
    }

    // A new widget that stores an id needs a line in DashboardTools saying which ids it may have.
    [TestMethod]
    public void EveryIdAWidgetStores_IsOneTheToolCanCheck()
    {
        string[] unknown = [.. AgentWidgetSettings.All.Select(x => AgentWidgetSettings.Create(x).GetType())
            .SelectMany(type => AgentWidgetSettings.SettingsOf(type).Where(x => !CanCheck(x)).Select(x => $"{type.Name}.{x.Name}"))];

        Assert.AreEqual(0, unknown.Length, string.Join(", ", unknown));
    }

    private static bool CanCheck(PropertyInfo setting)
    {
        Type type = Nullable.GetUnderlyingType(setting.PropertyType) ?? setting.PropertyType;

        return type == typeof(Guid) ? DashboardDesignerTools.IsKnownId(setting.Name)
            : !setting.Name.EndsWith("Id", StringComparison.Ordinal) || DashboardDesignerTools.IsLocation(setting);
    }
}
