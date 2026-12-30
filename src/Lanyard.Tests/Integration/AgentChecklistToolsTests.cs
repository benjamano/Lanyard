using System.Text.Json;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentChecklistToolsTests : AgentWorkTestBase
{
    [TestInitialize]
    public Task Setup() => TurnOnAsync(CompanyFeature.Checklists);

    [TestMethod]
    public async Task Manager_WritesAChecklist_AndStaffTickIt()
    {
        (_, McpClient manager) = await SignInAsync("checkmanager", "Manager");
        await using McpClient _m = manager;
        Guid checklist = Id(await CallAsync(manager, "lanyard_checklists_add", new { name = "Fridges", onlyWhenOpen = false }));
        await CallAsync(manager, "lanyard_checklists_add_task", new { checklistId = checklist, title = "Main fridge", answer = "Number", unit = "C", lowestReading = 0, highestReading = 5 });

        await CallAsync(manager, "lanyard_checklists_update", new { checklistId = checklist, dueRule = "AfterOpening" });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(15, (await ctx.Checklists.SingleAsync()).DueOffsetMinutes, "Not due the moment they open."));
        await CallAsync(manager, "lanyard_checklists_update", new { checklistId = checklist, dueRule = "None" });

        (string staffId, McpClient staff) = await SignInAsync("checkstaff", "Staff");
        await using McpClient _s = staff;
        JsonElement today = Items(await CallAsync(staff, "lanyard_checklists_today"), "checklists").Single();
        Guid item = Id(Items(today, "items").Single(), "itemId");

        // Only for people working today.
        await RefusalAsync(staff, "lanyard_checklists_tick", new { itemId = item, reading = 9 });
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.TimeEntries.Add(new TimeEntry { UserId = staffId, LocationId = Ipswich, ClockInUtc = DateTime.UtcNow.AddMinutes(-5) });
            await ctx.SaveChangesAsync();
        });
        await CallAsync(staff, "lanyard_checklists_tick", new { itemId = item, reading = 9, note = "Door was open" });

        await WithDbAsync(async (ctx, _) =>
        {
            ChecklistCompletion tick = await ctx.ChecklistCompletions.SingleAsync();
            Assert.AreEqual(staffId, tick.UserId);
            Assert.AreEqual(9m, tick.Reading);
        });

        JsonElement ticked = Items(Items(await CallAsync(staff, "lanyard_checklists_today"), "checklists").Single(), "items").Single();
        await CallAsync(staff, "lanyard_checklists_untick", new { tickId = Id(ticked.GetProperty("tick"), "tickId") });
        await WithDbAsync(async (ctx, _) => Assert.IsFalse((await ctx.ChecklistCompletions.SingleAsync()).IsActive));
    }

    [TestMethod]
    public async Task Staff_CantWriteChecklists_AndOtherCompaniesAreOutOfReach()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        Checklist other = new() { CompanyId = company, LocationId = location, Name = "Theirs" };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Checklists.Add(other);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient staff) = await SignInAsync("checkstaff", "Staff");
        await using McpClient _s = staff;
        await AssertNoToolsAsync(staff, "lanyard_checklists_add", "lanyard_checklists_update", "lanyard_checklists_set_archived");
        await RefusalAsync(staff, "lanyard_checklists_add", new { name = "Mine" });

        (_, McpClient admin) = await SignInAsync("checkadmin", "Admin");
        await using McpClient _a = admin;
        await RefusalAsync(admin, "lanyard_checklists_list", new { locationId = location });
        await RefusalAsync(admin, "lanyard_checklists_add", new { name = "Mine", locationId = location });
        await RefusalAsync(admin, "lanyard_checklists_update", new { checklistId = other.Id, name = "Taken" });
        await RefusalAsync(admin, "lanyard_checklists_set_archived", new { checklistId = other.Id, archived = true });
    }
}
