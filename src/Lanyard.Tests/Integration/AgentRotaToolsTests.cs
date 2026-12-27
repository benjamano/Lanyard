using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Application.Services.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentRotaToolsTests : AgentStaffTestBase
{
    // Ahead of any clock, on a Tuesday.
    private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(28 + (9 - (int)DateTime.UtcNow.DayOfWeek) % 7));
    private static readonly string Date = Day.ToString("yyyy-MM-dd");

    [TestInitialize]
    public Task SwitchOnAsync() => SetFeatureAsync(CompanyFeature.StaffScheduling, Ipswich, true);

    [TestMethod]
    public async Task MovingAHoliday_KeepsHowLongItIs()
    {
        (_, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;
        string At(int days) => Day.AddDays(days).ToString("yyyy-MM-dd");
        JsonElement closed = await CallAsync(manager, "lanyard_rota_holiday_save", new { name = "Refit", kind = "Closed", from = Date });
        Guid holidayId = closed.GetProperty("id").GetGuid();

        foreach (int days in new[] { -2, 3 })
        {
            JsonElement moved = await CallAsync(manager, "lanyard_rota_holiday_save", new { holidayId, from = At(days) });
            Assert.AreEqual(At(days), Value(moved, "from"));
            Assert.AreEqual(At(days), Value(moved, "to"));
        }
    }

    [TestMethod]
    public async Task Manager_BuildsAndPublishesTheRota_AndStaffAnswerIt()
    {
        (_, McpClient manager) = await ManagerAsync();
        (string staffId, McpClient staff) = await StaffAsync();
        await using McpClient _1 = manager, _2 = staff;

        Guid marshal = (await CallAsync(manager, "lanyard_positions_add", new { name = "Marshal" })).GetProperty("id").GetGuid();
        await CallAsync(manager, "lanyard_staff_positions_set", new { userId = staffId, positionIds = new[] { marshal } });

        JsonElement added = await CallAsync(manager, "lanyard_rota_shift_add", new { date = Date, startTime = "17:00", endTime = "01:00", userId = staffId, notes = "Bring keys" });
        Guid shiftId = added.GetProperty("shift").GetProperty("id").GetGuid();
        Assert.AreEqual(0, Items(await CallAsync(staff, "lanyard_my_shifts_list", new { from = Date, to = Date }), "shifts").Length, "A draft isn't shown to staff.");

        // Only the end changes. The rest stays as typed.
        await CallAsync(manager, "lanyard_rota_shift_update", new { shiftId, currentDate = Date, endTime = "23:00" });
        await WithDbAsync(async (ctx, _) =>
        {
            Shift stored = await ctx.Shifts.SingleAsync(x => x.Id == shiftId);
            Assert.AreEqual(TimeSpan.FromHours(6), stored.EndUtc - stored.StartUtc);
            Assert.AreEqual("Bring keys", stored.Notes);
            Assert.AreEqual(staffId, stored.UserId);
        });

        await CallAsync(manager, "lanyard_rota_publish", new { from = Date, to = Date });
        JsonElement mine = Items(await CallAsync(staff, "lanyard_my_shifts_list", new { from = Date, to = Date }), "shifts").Single();
        Assert.AreEqual("17:00", Value(mine, "startTime"));
        Assert.AreEqual("Marshal", Value(mine, "position"));

        // Approving needs a real database's transactions, so it's covered by ShiftClaimServiceTests.
        await CallAsync(staff, "lanyard_my_shifts_call_off", new { shiftId, reason = "Exam" });
        JsonElement request = Items(await CallAsync(manager, "lanyard_shift_requests_list"), "requests").Single();
        Guid requestId = request.GetProperty("requestId").GetGuid();
        Assert.AreEqual("Exam", Value(request, "note"));
        await RefusalAsync(staff, "lanyard_shift_requests_decide", new { requestId, approve = true });
        await CallAsync(staff, "lanyard_my_requests_withdraw", new { requestId });
        Assert.AreEqual(0, Items(await CallAsync(manager, "lanyard_shift_requests_list"), "requests").Length);

        await CallAsync(manager, "lanyard_rota_shift_release", new { shiftId });
        await WithDbAsync(async (ctx, _) => Assert.IsNull((await ctx.Shifts.SingleAsync(x => x.Id == shiftId)).UserId));
        Assert.AreEqual("Pending", Value(await CallAsync(staff, "lanyard_open_shifts_pick_up", new { shiftId }), "status"));
    }

    [TestMethod]
    public async Task Templates_AreAddedChangedAndUsedByAutoBuild()
    {
        (_, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;
        Guid marshal = (await CallAsync(manager, "lanyard_positions_add", new { name = "Marshal" })).GetProperty("id").GetGuid();

        JsonElement template = await CallAsync(manager, "lanyard_rota_template_add", new
        {
            name = "Late", day = Day.DayOfWeek.ToString(), startTime = "16:00", endTime = "20:00", positions = new[] { new { positionId = marshal, people = 2 } }
        });
        Guid id = template.GetProperty("id").GetGuid();
        JsonElement renamed = await CallAsync(manager, "lanyard_rota_template_update", new { templateId = id, name = "Evening" });
        Assert.AreEqual("Evening", Value(renamed, "name"));
        Assert.AreEqual(2, Items(renamed, "positions").Single().GetProperty("people").GetInt32());

        JsonElement preview = await CallAsync(manager, "lanyard_rota_auto_build_preview", new { from = Date, to = Date });
        Assert.AreEqual(2, Items(preview, "added").Length);
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(0, await ctx.Shifts.CountAsync(), "A preview saves nothing."));

        await CallAsync(manager, "lanyard_rota_auto_build_apply", new { from = Date, to = Date });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(2, await ctx.Shifts.CountAsync(x => x.IsActive)));

        await CallAsync(manager, "lanyard_rota_template_set_archived", new { templateId = id, archived = true });
        Assert.AreEqual(0, Items(await CallAsync(manager, "lanyard_rota_templates_list"), "templates").Length);
    }

    [TestMethod]
    public async Task OtherLocationsAndPeople_AreRefused()
    {
        (_, McpClient manager) = await ManagerAsync();
        (_, McpClient admin) = await AdminAsync();
        (_, McpClient staff) = await StaffAsync();
        await using McpClient _1 = manager, _2 = admin, _3 = staff;
        OtherCompany other = await AddOtherCompanyAsync();

        await RefusalAsync(manager, "lanyard_rota_get", new { from = Date, locationId = Wisbech });
        await RefusalAsync(admin, "lanyard_rota_get", new { from = Date, locationId = other.LocationId });
        await RefusalAsync(admin, "lanyard_rota_shift_add", new { date = Date, startTime = "10:00", endTime = "12:00", userId = other.UserId });
        await RefusalAsync(admin, "lanyard_rota_publish", new { from = Date, to = Date, locationId = other.LocationId });
        await AssertNotOfferedAsync(staff, "lanyard_rota_get", "lanyard_rota_shift_add", "lanyard_shift_requests_decide", "lanyard_time_off_decide", "lanyard_timesheets_get");
        await RefusalAsync(staff, "lanyard_rota_get", new { from = Date });
    }

    // Switched off before anything asks, because the switches are cached for a short while.
    [TestMethod]
    public async Task WithoutTheFeature_NothingIsOffered()
    {
        await SetFeatureAsync(CompanyFeature.StaffScheduling, Ipswich, false);
        (_, McpClient manager) = await ManagerAsync();
        await using McpClient _1 = manager;

        await AssertNotOfferedAsync(manager, "lanyard_rota_get", "lanyard_my_shifts_list", "lanyard_my_calendar_link_status", "lanyard_time_off_list", "lanyard_positions_list", "lanyard_timesheets_get");
        await RefusalAsync(manager, "lanyard_rota_get", new { from = Date });
    }

    [TestMethod]
    public async Task TimeOffAndAvailability_AreAskedForAndDecided()
    {
        (_, McpClient manager) = await ManagerAsync();
        (string staffId, McpClient staff) = await StaffAsync();
        (_, McpClient colleague) = await StaffAsync("colleague");
        await using McpClient _1 = manager, _2 = staff, _3 = colleague;

        Guid holiday = Items(await CallAsync(staff, "lanyard_my_time_off_list"), "types")[0].GetProperty("id").GetGuid();
        JsonElement asked = await CallAsync(staff, "lanyard_my_time_off_request", new { typeId = holiday, from = Date, to = Date, notes = "Wedding" });
        Guid requestId = asked.GetProperty("request").GetProperty("id").GetGuid();
        await RefusalAsync(colleague, "lanyard_my_time_off_cancel", new { requestId });
        await RefusalAsync(manager, "lanyard_time_off_decide", new { requestId, approve = false });
        Assert.AreEqual("Approved", Value(await CallAsync(manager, "lanyard_time_off_decide", new { requestId, approve = true }), "status"));

        JsonElement saved = await CallAsync(staff, "lanyard_availability_save", new { day = "Monday", startTime = "09:00", endTime = "15:00", notes = "College" });
        Guid windowId = Items(saved, "windows").Single().GetProperty("id").GetGuid();
        JsonElement changed = await CallAsync(staff, "lanyard_availability_save", new { windowId, endTime = "16:00" });
        JsonElement window = Items(changed, "windows").Single();
        Assert.AreEqual("09:00", Value(window, "startTime"));
        Assert.AreEqual("16:00", Value(window, "endTime"));
        Assert.AreEqual("College", Value(window, "notes"));

        Assert.AreEqual(1, Items(await CallAsync(manager, "lanyard_availability_get", new { userId = staffId }), "windows").Length);
        await RefusalAsync(colleague, "lanyard_availability_get", new { userId = staffId });
        await RefusalAsync(colleague, "lanyard_availability_remove", new { windowId });
        await CallAsync(staff, "lanyard_availability_set_preference", new { maxShiftsPerWeek = 3, maxHoursPerWeek = 20 });
        JsonElement preference = await CallAsync(staff, "lanyard_availability_set_preference", new { clear = new[] { "maxShiftsPerWeek" } });
        Assert.IsNull(Value(preference, "maxShiftsPerWeek"));
        Assert.AreEqual(20m, preference.GetProperty("maxHoursPerWeek").GetDecimal());
    }

    [TestMethod]
    public async Task Timesheets_AreAddedCorrectedApprovedAndExported()
    {
        (_, McpClient manager) = await ManagerAsync();
        (string staffId, McpClient staff) = await StaffAsync();
        await using McpClient _1 = manager, _2 = staff;
        string yesterday = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd");

        JsonElement added = await CallAsync(manager, "lanyard_timesheets_entry_add", new { userId = staffId, date = yesterday, clockIn = "10:00", clockOut = "14:00", notes = "Forgot" });
        Guid entryId = added.GetProperty("entryId").GetGuid();
        Assert.AreEqual(4m, added.GetProperty("hours").GetDecimal());

        JsonElement changed = await CallAsync(manager, "lanyard_timesheets_entry_update", new { entryId, currentDate = yesterday, clockOut = "15:30" });
        Assert.AreEqual(5.5m, changed.GetProperty("hours").GetDecimal());
        Assert.AreEqual("10:00", Value(changed, "clockIn"));
        await WithDbAsync(async (ctx, _) => Assert.AreEqual("Forgot", (await ctx.TimeEntries.SingleAsync()).Notes));

        JsonElement hours = await CallAsync(staff, "lanyard_my_hours_list", new { from = yesterday, to = yesterday });
        Assert.AreEqual(5.5m, hours.GetProperty("totalHours").GetDecimal());

        JsonElement totals = await CallAsync(manager, "lanyard_timesheets_export", new { from = yesterday, to = yesterday });
        Assert.AreEqual(1, totals.GetProperty("people").GetInt32());
        Assert.IsNull(Value(totals, "csv"), "Names are only given when asked for.");
        StringAssert.Contains(Value(await CallAsync(manager, "lanyard_timesheets_export", new { from = yesterday, to = yesterday, includeFile = true }), "csv"), "agentstaff");

        await CallAsync(manager, "lanyard_timesheets_entry_remove", new { entryId });
        Assert.AreEqual(0, Items(await CallAsync(staff, "lanyard_my_hours_list", new { from = yesterday, to = yesterday }), "entries").Length);
    }

    [TestMethod]
    public async Task ContractsAllowancesAndSettings_ChangeOnlyWhatIsPassed()
    {
        (_, McpClient manager) = await ManagerAsync();
        (string staffId, McpClient staff) = await StaffAsync();
        await using McpClient _1 = manager, _2 = staff;
        OtherCompany other = await AddOtherCompanyAsync();
        string wisbech = await AddWisbechStaffAsync();

        await CallAsync(manager, "lanyard_contracts_update", new { minHoursPerWeek = 8m, maxHoursPerWeek = 30m });
        JsonElement own = await CallAsync(manager, "lanyard_contracts_update", new { userId = staffId, maxHoursPerWeek = 16m });
        Assert.AreEqual("User", Value(own.GetProperty("maxHoursPerWeek"), "from"));
        Assert.AreEqual(8m, own.GetProperty("minHoursPerWeek").GetProperty("value").GetDecimal());
        Assert.AreEqual("Company", Value(own.GetProperty("minHoursPerWeek"), "from"));
        JsonElement cleared = await CallAsync(manager, "lanyard_contracts_update", new { userId = staffId, clear = new[] { "maxHoursPerWeek" } });
        Assert.AreEqual(30m, cleared.GetProperty("maxHoursPerWeek").GetProperty("value").GetDecimal());

        Guid typeId = (await CallAsync(manager, "lanyard_time_off_types_add", new { name = "Study leave", paid = true, usesAllowance = true })).GetProperty("id").GetGuid();
        await CallAsync(manager, "lanyard_time_off_allowances_set", new { change = new { typeId, mode = "Amount", hours = 40 }, userId = staffId });
        JsonElement allowance = Items(await CallAsync(manager, "lanyard_time_off_allowances_get", new { userId = staffId })).Single(x => Value(x, "type") == "Study leave");
        Assert.AreEqual(40m, allowance.GetProperty("hoursPerYear").GetDecimal());
        Assert.AreEqual("True", Value(await CallAsync(manager, "lanyard_time_off_types_update", new { typeId, archived = true }), "archived"));
        Assert.AreEqual("False", Value(await CallAsync(manager, "lanyard_time_off_types_update", new { typeId, archived = false }), "archived"));

        JsonElement before = await CallAsync(manager, "lanyard_rota_settings_get");
        JsonElement after = await CallAsync(manager, "lanyard_rota_settings_update", new { hoursPerDay = 7.5m });
        Assert.AreEqual(7.5m, after.GetProperty("hoursPerDay").GetDecimal());
        Assert.AreEqual(Value(before, "clockInWindowMinutes"), Value(after, "clockInWindowMinutes"));

        await CallAsync(manager, "lanyard_staff_pin_set", new { userId = staffId, pin = "4821" });
        Assert.AreEqual("True", Value(await CallAsync(staff, "lanyard_my_pin_status"), "hasPin"));

        foreach (string userId in new[] { other.UserId, wisbech })
        {
            await RefusalAsync(manager, "lanyard_contracts_get", new { userId });
            await RefusalAsync(manager, "lanyard_contracts_update", new { userId, maxHoursPerWeek = 1m });
            await RefusalAsync(manager, "lanyard_time_off_allowances_get", new { userId });
            await RefusalAsync(manager, "lanyard_staff_positions_get", new { userId });
            await RefusalAsync(manager, "lanyard_staff_pin_set", new { userId, pin = "4821" });
            await RefusalAsync(manager, "lanyard_staff_under_18_set", new { userId, dateOfBirth = "2010-01-01" });
        }
    }
}
