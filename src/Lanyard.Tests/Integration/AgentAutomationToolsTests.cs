using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentAutomationToolsTests : AgentWorkTestBase
{
    private readonly Client _ours = new() { Name = "Arena PC", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, LocationId = Ipswich };

    private object Rule(Guid kiosk, Guid? actionKiosk = null) => new
    {
        name = "Close down", kioskId = kiosk, trigger = new { type = "Scheduled", time = "21:30", days = new[] { "Monday" } },
        onlyIf = new object[] { new { type = "TimeWindow", from = "20:00", to = "23:00" } },
        actions = new object[] { new { type = "MusicControl", kioskId = actionKiosk ?? kiosk, operation = "Pause" } }
    };

    [TestInitialize]
    public Task Setup() => WithDbAsync(async (ctx, _) =>
    {
        ctx.Clients.Add(_ours);
        await ctx.SaveChangesAsync();
    });

    [TestMethod]
    public async Task Admin_MakesChangesAndDeletesARule()
    {
        (_, McpClient admin) = await SignInAsync("autoadmin", "Admin");
        await using McpClient _a = admin;
        Guid rule = Id(await CallAsync(admin, "lanyard_automation_save_rule", Rule(_ours.Id)));

        JsonElement changed = await CallAsync(admin, "lanyard_automation_save_rule", new { ruleId = rule, name = "Closing" });
        Assert.AreEqual("Closing", changed.GetProperty("name").GetString());
        Assert.AreEqual("21:30", changed.GetProperty("trigger").GetProperty("time").GetString(), "What isn't passed isn't touched.");
        Assert.AreEqual(1, Items(changed, "onlyIf").Length);
        Assert.AreEqual("Pause", Items(changed, "actions").Single().GetProperty("operation").GetString());

        await CallAsync(admin, "lanyard_automation_set_enabled", new { ruleId = rule, enabled = false });
        await WithDbAsync(async (ctx, _) => Assert.IsFalse((await ctx.AutomationRules.SingleAsync(x => x.Id == rule)).IsEnabled));

        await CallAsync(admin, "lanyard_automation_set_all_enabled", new { enabled = false });
        Assert.IsFalse((await CallAsync(admin, "lanyard_automation_list")).GetProperty("automationOn").GetBoolean());
        await CallAsync(admin, "lanyard_automation_set_all_enabled", new { enabled = true });

        await CallAsync(admin, "lanyard_automation_delete", new { ruleId = rule });
        await RefusalAsync(admin, "lanyard_automation_get", new { ruleId = rule });
    }

    [TestMethod]
    public async Task OnlyAdmins_AndOnlyTheirOwnCompanysRulesAndKiosks()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        Client theirs = new() { Name = "Their PC", CompanyId = company, LocationId = location };
        AutomationRule theirRule = new() { Name = "Theirs", CompanyId = company, TriggerClientId = theirs.Id, TriggerClient = theirs, IsActive = true, IsEnabled = true };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.AutomationRules.Add(theirRule);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient manager) = await SignInAsync("automanager", "Manager");
        await using McpClient _m = manager;
        await AssertNoToolsAsync(manager, "lanyard_automation_list", "lanyard_automation_save_rule", "lanyard_automation_test");
        await RefusalAsync(manager, "lanyard_automation_save_rule", Rule(_ours.Id));

        (_, McpClient admin) = await SignInAsync("autoadmin", "Admin");
        await using McpClient _a = admin;
        await RefusalAsync(admin, "lanyard_automation_save_rule", Rule(theirs.Id));
        await RefusalAsync(admin, "lanyard_automation_save_rule", Rule(_ours.Id, theirs.Id));
        await RefusalAsync(admin, "lanyard_automation_get", new { ruleId = theirRule.Id });
        await RefusalAsync(admin, "lanyard_automation_set_enabled", new { ruleId = theirRule.Id, enabled = false });
        await RefusalAsync(admin, "lanyard_automation_delete", new { ruleId = theirRule.Id });
        await RefusalAsync(admin, "lanyard_automation_test", new { ruleId = theirRule.Id });
        await WithDbAsync(async (ctx, _) => Assert.IsTrue((await ctx.AutomationRules.SingleAsync(x => x.Id == theirRule.Id)) is { IsActive: true, IsEnabled: true }));
    }
}
