using System.ComponentModel;
using System.Text;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record TimesheetEntry(
    Guid? EntryId, string Date, string? ShiftStart, string? ShiftEnd, string? ClockIn, string? ClockOut, decimal? Hours, bool Approved, bool NeedsReview, string? ReviewReason, string? Notes);

public record TimesheetPersonInfo(string UserId, string Name, decimal ClockedHours, decimal RotaHours, List<TimesheetEntry> Lines);

public record Timesheet(int LocationId, string From, string To, int WaitingForApproval, List<TimesheetPersonInfo> People);

public record TimeEntrySaved(Guid EntryId, string Date, string ClockIn, string? ClockOut, decimal? Hours, bool Approved);

public record TimesheetExportAnswer(
    string From, string To, int People, decimal ApprovedHours, decimal PaidHours, int WaitingForApproval, int NeedReview, int StillClockedIn, string? FileName, string? Csv);

public record TerminalInfo(Guid Id, int LocationId, string? Location, string Name, string? LastUsed);

public record PinStatus(bool HasPin, string? SetOn);

// The Timesheets and Clock-in terminals pages, and staff clock-in PINs from the user editor.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class TimesheetTools(
    ITimeEntryService time, ITimesheetExportService export, IClockInTerminalService terminals, IClockInPinService pins, AgentCaller caller, TimeProvider timeProvider)
{
    private const int MaxDays = 42;

    [McpServerTool(Name = "lanyard_timesheets_get", Title = "Timesheets", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Clocked hours beside the published rota, by person. A line with no entryId is a shift nobody clocked in for.")]
    public async Task<Timesheet> GetAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd, up to 42 days.")] string to,
        [Description("Only this person.")] string? userId = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);
        TimesheetView view = await LoadAsync(first, last, locationId);

        return new Timesheet(view.LocationId, ToolFormat.Date(first), ToolFormat.Date(last), view.AwaitingApprovalCount,
            [.. view.People.Where(x => userId is null || x.UserId == userId).Select(x => new TimesheetPersonInfo(x.UserId, x.DisplayName, Math.Round(x.ClockedHours, 2), Math.Round(x.ScheduledHours, 2),
                [.. x.Lines.Select(l => new TimesheetEntry(
                    l.Entry?.Id, ToolFormat.Date(l.Date), ToolFormat.OptionalTime(l.Shift?.StartUtc), ToolFormat.OptionalTime(l.Shift?.EndUtc), ToolFormat.OptionalTime(l.Entry?.ClockInUtc),
                    ToolFormat.OptionalTime(l.Entry?.ClockOutUtc), Hours(l.Entry), l.Entry?.IsApproved == true, l.Entry?.NeedsReview == true, l.Entry?.ReviewReason, l.Entry?.Notes))]))]);
    }

    [McpServerTool(Name = "lanyard_timesheets_entry_add", Title = "Add clocked time", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds time someone worked but didn't clock. A finished entry is approved as you save it, unless it's your own and you're not an Admin.")]
    public async Task<TimeEntrySaved> AddAsync(
        [Description("Someone at that location.")] string userId,
        [Description("yyyy-MM-dd")] string date,
        [Description("HH:mm")] string clockIn,
        [Description("HH:mm. At or before clockIn means the next day. Leave out if they're still working.")] string? clockOut = null,
        string? notes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly day = AgentCaller.ParseDate(date, nameof(date));
        TimeOnly start = AgentCaller.ParseTime(clockIn, nameof(clockIn));

        return await SaveAsync(new TimeEntry
        {
            UserId = userId,
            LocationId = await caller.ResolveLocationAsync(locationId),
            ClockInUtc = RotaTime.ToUtc(day, start),
            ClockOutUtc = clockOut is null ? null : ToolFormat.Times(day, start, AgentCaller.ParseTime(clockOut, nameof(clockOut))).EndUtc,
            Notes = notes
        });
    }

    [McpServerTool(Name = "lanyard_timesheets_entry_update", Title = "Correct clocked time", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Corrects a time entry. Only what you pass is changed. Saving a finished entry approves it and clears any review flag, unless it's your own and you're not an Admin.")]
    public async Task<TimeEntrySaved> UpdateAsync(
        Guid entryId,
        [Description("The day the entry is on now, yyyy-MM-dd.")] string currentDate,
        [Description("yyyy-MM-dd")] string? newDate = null,
        [Description("HH:mm")] string? clockIn = null,
        [Description("HH:mm. An empty string means they're still working.")] string? clockOut = null,
        [Description("An empty string removes the notes.")] string? notes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly day = AgentCaller.ParseDate(currentDate, nameof(currentDate));
        TimeEntry entry = (await LoadAsync(day, day, locationId)).People.SelectMany(x => x.Lines).FirstOrDefault(x => x.Entry?.Id == entryId)?.Entry
            ?? throw new McpException($"There is no time entry with that id on {ToolFormat.Date(day)}. Call lanyard_timesheets_get to find it.");
        TimeOnly start = clockIn is null ? RotaTime.LocalTime(entry.ClockInUtc) : AgentCaller.ParseTime(clockIn, nameof(clockIn));
        DateOnly on = newDate is null ? RotaTime.LocalDate(entry.ClockInUtc) : AgentCaller.ParseDate(newDate, nameof(newDate));
        TimeOnly? end = clockOut is null
            ? entry.ClockOutUtc is DateTime current ? RotaTime.LocalTime(current) : null
            : string.IsNullOrWhiteSpace(clockOut) ? null : AgentCaller.ParseTime(clockOut, nameof(clockOut));

        // Untouched times keep their seconds, so a notes-only change doesn't alter anyone's pay.
        return await SaveAsync(new TimeEntry
        {
            Id = entry.Id,
            UserId = entry.UserId,
            LocationId = entry.LocationId,
            ClockInUtc = clockIn is null && newDate is null ? entry.ClockInUtc : RotaTime.ToUtc(on, start),
            ClockOutUtc = clockIn is null && newDate is null && clockOut is null ? entry.ClockOutUtc : end is TimeOnly finish ? ToolFormat.Times(on, start, finish).EndUtc : null,
            Notes = ToolFormat.Text(notes, entry.Notes)
        });
    }

    [McpServerTool(Name = "lanyard_timesheets_entry_remove", Title = "Remove clocked time", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes a time entry, so its hours aren't paid.")]
    public async Task<bool> RemoveAsync(Guid entryId) =>
        AgentCaller.Unwrap(await time.DeactivateEntryAsync(await caller.GetScopeAsync(), entryId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_timesheets_approve", Title = "Approve one time entry", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approves a finished time entry for pay. Only an Admin can approve their own.")]
    public async Task<bool> ApproveAsync(Guid entryId) =>
        AgentCaller.Unwrap(await time.ApproveEntryAsync(await caller.GetScopeAsync(), entryId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_timesheets_approve_all", Title = "Approve timesheets", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approves every finished entry between two dates, except those flagged for review. Returns how many were approved.")]
    public async Task<int> ApproveAllAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd, up to 42 days.")] string to,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);

        return AgentCaller.Unwrap(await time.ApproveAllAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last, await caller.GetUserIdAsync()));
    }

    [McpServerTool(Name = "lanyard_timesheets_export", Title = "Export timesheets for payroll", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approved hours for payroll. Without includeFile it gives the totals and what would be left out; with it, the CSV as well. Leave out both dates for the last pay period.")]
    public async Task<TimesheetExportAnswer> ExportAsync(
        [Description("yyyy-MM-dd")] string? from = null,
        [Description("yyyy-MM-dd")] string? to = null,
        [Description("Include the CSV: staff names and hours.")] bool includeFile = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        DateOnly first, last;

        if (from is null && to is null)
        {
            PayPeriodPresets periods = AgentCaller.Unwrap(await export.GetPayPeriodPresetsAsync(await caller.GetCompanyIdAsync(), RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime)));

            if (!periods.IsConfigured)
            {
                throw new McpException("The pay period isn't set in Rota settings, so give both dates.");
            }

            (first, last) = (periods.Previous.From, periods.Previous.To);
        }
        else
        {
            first = AgentCaller.ParseDate(from ?? string.Empty, nameof(from));
            last = AgentCaller.ParseDate(to ?? string.Empty, nameof(to));
        }

        if (!includeFile)
        {
            return Describe(AgentCaller.Unwrap(await export.PreviewAsync(await caller.GetScopeAsync(), location, first, last)), null, null);
        }

        TimesheetExportFile file = AgentCaller.Unwrap(await export.ExportCsvAsync(await caller.GetScopeAsync(), location, first, last, await caller.GetUserIdAsync()));

        return Describe(file.Summary, file.FileName, Encoding.UTF8.GetString(file.Content).TrimStart('\uFEFF'));
    }

    [McpServerTool(Name = "lanyard_clock_in_terminals_list", Title = "Clock-in terminals", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The tablets staff clock in on. A new one is paired on the tablet itself.")]
    public async Task<List<TerminalInfo>> TerminalsAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        List<ClockInTerminal> found = AgentCaller.Unwrap(await terminals.GetTerminalsAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId)));

        return [.. found.Select(x => new TerminalInfo(x.Id, x.LocationId, x.Location?.Name, x.Name, ToolFormat.OptionalDateTime(x.LastSeenUtc)))];
    }

    [McpServerTool(Name = "lanyard_clock_in_terminals_rename", Title = "Rename a clock-in terminal", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes the name a clock-in tablet is listed under.")]
    public async Task<bool> RenameTerminalAsync(Guid terminalId, string name) =>
        AgentCaller.Unwrap(await terminals.RenameAsync(await caller.GetScopeAsync(), terminalId, name));

    [McpServerTool(Name = "lanyard_clock_in_terminals_unpair", Title = "Unpair a clock-in terminal", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops a tablet being used to clock in, straight away. Someone has to pair it again on the tablet.")]
    public async Task<bool> UnpairTerminalAsync(Guid terminalId) =>
        AgentCaller.Unwrap(await terminals.RevokeAsync(await caller.GetScopeAsync(), terminalId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_staff_pin_status", Title = "Whether someone has a clock-in PIN", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether someone has a clock-in PIN. The PIN itself can't be read.")]
    public async Task<PinStatus> PinStatusAsync([Description("From lanyard_people_list.")] string userId)
    {
        await caller.RequirePersonAsync(userId);

        return Describe(AgentCaller.Unwrap(await pins.GetStatusAsync(userId)));
    }

    [McpServerTool(Name = "lanyard_staff_pin_set", Title = "Set or remove someone's clock-in PIN", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets a clock-in PIN for a member of staff, or removes it. Tell them the new PIN: Lanyard doesn't.")]
    public async Task<PinStatus> SetPinAsync(
        [Description("From lanyard_people_list.")] string userId,
        [Description("4 to 6 digits. An empty string removes the PIN.")] string pin)
    {
        await caller.RequirePersonAsync(userId);

        AgentCaller.Unwrap(string.IsNullOrWhiteSpace(pin)
            ? await pins.ClearPinForUserAsync(await caller.GetScopeAsync(), userId)
            : await pins.SetPinForUserAsync(await caller.GetScopeAsync(), userId, pin, await caller.GetUserIdAsync()));

        return Describe(AgentCaller.Unwrap(await pins.GetStatusAsync(userId)));
    }

    internal static PinStatus Describe(ClockInPinStatus x) => new(x.HasPin, ToolFormat.OptionalDate(x.SetDate));

    private async Task<TimesheetView> LoadAsync(DateOnly from, DateOnly to, int? locationId) =>
        AgentCaller.Unwrap(await time.GetTimesheetAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), from, to));

    private async Task<TimeEntrySaved> SaveAsync(TimeEntry entry)
    {
        TimeEntry saved = AgentCaller.Unwrap(await time.SaveEntryAsync(await caller.GetScopeAsync(), entry, await caller.GetUserIdAsync()));

        return new TimeEntrySaved(saved.Id, ToolFormat.Date(saved.ClockInUtc), ToolFormat.Time(saved.ClockInUtc), ToolFormat.OptionalTime(saved.ClockOutUtc), Hours(saved), saved.IsApproved);
    }

    private static decimal? Hours(TimeEntry? entry) => entry?.ClockedHours is decimal hours ? Math.Round(hours, 2) : null;

    private static TimesheetExportAnswer Describe(TimesheetExportSummary x, string? fileName, string? csv) => new(
        ToolFormat.Date(x.From), ToolFormat.Date(x.To), x.People, Math.Round(x.ApprovedMinutes / 60m, 2), Math.Round(x.PaidMinutes / 60m, 2),
        x.AwaitingApproval, x.NeedsReview, x.StillClockedIn, fileName, csv);
}
