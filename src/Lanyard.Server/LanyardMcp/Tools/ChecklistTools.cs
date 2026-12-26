using System.ComponentModel;
using Lanyard.Application.Services.Checklists;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ChecklistTickInfo(Guid TickId, string By, string At, string? Note, decimal? Reading);

public record ChecklistItemInfo(Guid ItemId, Guid? TaskId, string Title, string? Detail, string Answer, string? Unit, decimal? LowestReading, decimal? HighestReading, ChecklistTickInfo? Tick);

public record ChecklistRunInfo(Guid ChecklistId, string Name, string? Description, string Status, string? Due, int Done, int Total, bool CanTick, string? CantTickReason, List<ChecklistItemInfo> Items);

public record ChecklistDayInfo(int LocationId, string Location, string Date, List<ChecklistRunInfo> Checklists);

public record ChecklistDone(string Message);

public record ChecklistHistoryInfo(string Date, string Name, string Status, int Done, int Total, string? Due, string? LastTick);

public record ChecklistHistoryList(int LocationId, string From, string To, List<ChecklistHistoryInfo> Days);

public record ChecklistReadingInfo(string At, decimal Reading, string Status, string By, string? Note, decimal? LowestReading, decimal? HighestReading);

public record ChecklistReadingList(Guid TaskId, string Task, string Checklist, string Location, string? Unit, decimal? LowestReading, decimal? HighestReading, string From, string To, int OutOfRange, List<ChecklistReadingInfo> Readings);

public record ChecklistTaskInfo(Guid TaskId, string Title, string? Detail, string Answer, string? Unit, decimal? LowestReading, decimal? HighestReading, string ReadingAlert);

public record ChecklistInfo(
    Guid Id, int LocationId, string Name, string? Description, string Days, bool OnlyWhenOpen, string DueRule, int DueOffsetMinutes, string? DueTime,
    Guid? StaffPositionId, string? StaffPosition, bool Archived, List<ChecklistTaskInfo> Tasks);

public record ChecklistList(int LocationId, List<ChecklistInfo> Checklists);

// The Checklists page every member of staff has.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.Checklists)]
public class ChecklistTools(IChecklistRunService runs, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_checklists_today", Title = "Today's checklists", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Today's checklists where you're working, with each task and who has ticked it. That's the location you're clocked in at, or your current one.")]
    public async Task<ChecklistDayInfo> TodayAsync() =>
        Describe(AgentCaller.Unwrap(await runs.GetMyTodayAsync(await caller.GetUserIdAsync(), await caller.GetScopeAsync())));

    [McpServerTool(Name = "lanyard_checklists_tick", Title = "Tick a checklist task", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Ticks one of today's tasks in your name. A tick is a record that the task was done, so only tick what the person says they have done. "
        + "A reading outside the task's range can raise an alert and notify managers.")]
    public async Task<ChecklistDone> TickAsync(
        [Description("itemId from today's checklists.")] Guid itemId,
        [Description("The reading, for a Number task. At most two decimal places.")] decimal? reading = null,
        [Description("Kept on a TickWithNote task, or with a reading outside its range.")] string? note = null)
    {
        AgentCaller.Unwrap(await runs.CompleteAsync(await caller.GetUserIdAsync(), await caller.GetScopeAsync(), itemId, note, reading));

        return new ChecklistDone("Ticked.");
    }

    [McpServerTool(Name = "lanyard_checklists_untick", Title = "Take a tick back", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes back a tick made today: your own, or anyone's if you manage the location.")]
    public async Task<ChecklistDone> UntickAsync([Description("tickId from today's checklists.")] Guid tickId)
    {
        AgentCaller.Unwrap(await runs.UndoAsync(await caller.GetUserIdAsync(), await caller.GetScopeAsync(), tickId));

        return new ChecklistDone("Taken back.");
    }

    internal static ChecklistDayInfo Describe(ChecklistDayView day) => new(day.LocationId, day.LocationName, AgentText.Date(day.VenueDate),
        [.. day.Runs.Select(run => new ChecklistRunInfo(run.ChecklistId, run.Name, run.Description, run.Status.ToString(), AgentText.DateAndTime(run.DueUtc),
            run.Done, run.Total, run.CanTick, run.CantTickReason,
            [.. run.Items.Select(x => new ChecklistItemInfo(x.ItemId, x.TaskId, x.Title, x.Detail, x.Response.ToString(), x.Unit, x.MinReading, x.MaxReading,
                x.Tick is ChecklistTickView tick ? new ChecklistTickInfo(tick.CompletionId, tick.Name, AgentText.DateAndTime(tick.CompletedUtc), tick.Note, tick.Reading) : null))]))]);
}

// The Checklists today, readings and set-up pages. The services also check the location.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Checklists)]
public class ChecklistManagerTools(IChecklistService checklists, IChecklistRunService runs, AgentCaller caller, TimeProvider timeProvider)
{
    // What the checklist page starts with.
    private const int UsualDueOffset = 15;

    private DateOnly Today => RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime);

    [McpServerTool(Name = "lanyard_checklists_day", Title = "Checklists on a day", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("A location's checklists on one day, today or earlier, with who ticked what and when.")]
    public async Task<ChecklistDayInfo> DayAsync(
        [Description("yyyy-MM-dd. Leave out for today.")] string? date = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly day = date is null ? Today : AgentCaller.ParseDate(date, nameof(date));

        if (day > Today)
        {
            throw new McpException("Choose today or an earlier day.");
        }

        int location = await caller.ResolveLocationAsync(locationId);

        return ChecklistTools.Describe(AgentCaller.Unwrap(await runs.GetDayBoardAsync(await caller.GetScopeAsync(), await caller.GetUserIdAsync(), location, day)));
    }

    [McpServerTool(Name = "lanyard_checklists_history", Title = "Checklist history", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How each checklist went on each day, newest first, up to 62 days. Missed ones are included.")]
    public async Task<ChecklistHistoryList> HistoryAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd. Leave out for today.")] string? to = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));
        DateOnly last = to is null ? Today : AgentCaller.ParseDate(to, nameof(to));
        int location = await caller.ResolveLocationAsync(locationId);
        List<ChecklistHistoryRow> rows = AgentCaller.Unwrap(await runs.GetHistoryAsync(await caller.GetScopeAsync(), location, first, last));

        return new ChecklistHistoryList(location, AgentText.Date(first), AgentText.Date(last),
            [.. rows.Select(x => new ChecklistHistoryInfo(AgentText.Date(x.VenueDate), x.Name, x.Status.ToString(), x.Done, x.Total, AgentText.DateAndTime(x.DueUtc), AgentText.DateAndTime(x.LastTickUtc)))]);
    }

    [McpServerTool(Name = "lanyard_checklists_readings", Title = "Checklist readings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every reading taken for one Number task, such as a fridge temperature, oldest first, up to 92 days. Each keeps the range it was judged against.")]
    public async Task<ChecklistReadingList> ReadingsAsync(
        Guid taskId,
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd. Leave out for today.")] string? to = null)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));
        DateOnly last = to is null ? Today : AgentCaller.ParseDate(to, nameof(to));
        ChecklistReadingHistory history = AgentCaller.Unwrap(await runs.GetReadingHistoryAsync(await caller.GetScopeAsync(), taskId, first, last));

        return new ChecklistReadingList(history.TaskId, history.TaskTitle, history.ChecklistName, history.LocationName, history.Unit, history.MinReading, history.MaxReading,
            AgentText.Date(history.From), AgentText.Date(history.To), history.OutOfRangeCount,
            [.. history.Points.Select(x => new ChecklistReadingInfo(AgentText.DateAndTime(x.CompletedUtc), x.Reading, x.Status.ToString(), x.TickedBy, x.Note, x.MinReading, x.MaxReading))]);
    }

    [McpServerTool(Name = "lanyard_checklists_list", Title = "List checklists", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How a location's checklists are set up: their days, due times and tasks.")]
    public async Task<ChecklistList> ListAsync(
        bool includeArchived = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        List<Checklist> found = AgentCaller.Unwrap(await checklists.GetChecklistsAsync(await caller.GetScopeAsync(), location, includeArchived));

        return new ChecklistList(location, [.. found.Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_checklists_add", Title = "Add a checklist", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes a checklist with no tasks yet. Add those with lanyard_checklists_add_task. Staff see it on the days it runs.")]
    public async Task<ChecklistInfo> AddAsync(
        string name,
        string? description = null,
        [Description("Day names, or EveryDay, Weekdays or Weekends. Leave out for every day.")] string[]? days = null,
        [Description("Skip days the location is closed.")] bool onlyWhenOpen = true,
        [Description("None, AfterOpening, BeforeClosing or FixedTime")] string dueRule = "None",
        [Description("Minutes after opening or before closing.")] int dueOffsetMinutes = UsualDueOffset,
        [Description("HH:mm, for FixedTime.")] string? dueTime = null,
        [Description("Only people with this position, and managers, can tick it.")] Guid? staffPositionId = null,
        [Description("Leave out for your current location.")] int? locationId = null) =>
        await SaveAsync(new Checklist
        {
            // The service sets the company from the location.
            CompanyId = 0,
            LocationId = await caller.ResolveLocationAsync(locationId),
            Name = name,
            Description = description,
            Days = days is null ? ChecklistDays.EveryDay : ParseDays(days),
            OnlyWhenOpen = onlyWhenOpen,
            DueRule = AgentCaller.ParseEnum<ChecklistDueRule>(dueRule, nameof(dueRule)),
            DueOffsetMinutes = dueOffsetMinutes,
            DueTime = string.IsNullOrWhiteSpace(dueTime) ? null : AgentCaller.ParseTime(dueTime, nameof(dueTime)),
            StaffPositionId = staffPositionId
        });

    [McpServerTool(Name = "lanyard_checklists_update", Title = "Change a checklist", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a checklist's settings. Only what you pass is changed; an empty string clears the description or position. "
        + "Past days, and today once someone has ticked something, stay as they were.")]
    public async Task<ChecklistInfo> UpdateAsync(
        Guid checklistId,
        string? name = null,
        string? description = null,
        [Description("Day names, or EveryDay, Weekdays or Weekends.")] string[]? days = null,
        bool? onlyWhenOpen = null,
        [Description("None, AfterOpening, BeforeClosing or FixedTime")] string? dueRule = null,
        [Description("Minutes after opening or before closing. Starts at 15.")] int? dueOffsetMinutes = null,
        [Description("HH:mm, for FixedTime.")] string? dueTime = null,
        [Description("Only people with this position, and managers, can tick it.")] string? staffPositionId = null)
    {
        Checklist checklist = await LoadAsync(checklistId);
        checklist.Name = name ?? checklist.Name;
        checklist.Description = AgentText.Change(description, checklist.Description);
        checklist.Days = days is null ? checklist.Days : ParseDays(days);
        checklist.OnlyWhenOpen = onlyWhenOpen ?? checklist.OnlyWhenOpen;
        bool hadOffset = checklist.DueRule is ChecklistDueRule.AfterOpening or ChecklistDueRule.BeforeClosing;
        checklist.DueRule = dueRule is null ? checklist.DueRule : AgentCaller.ParseEnum<ChecklistDueRule>(dueRule, nameof(dueRule));
        checklist.DueOffsetMinutes = dueOffsetMinutes ?? (hadOffset ? checklist.DueOffsetMinutes : UsualDueOffset);
        checklist.DueTime = string.IsNullOrWhiteSpace(dueTime) ? checklist.DueTime : AgentCaller.ParseTime(dueTime, nameof(dueTime));
        checklist.StaffPositionId = AgentText.ChangeId(staffPositionId, checklist.StaffPositionId, nameof(staffPositionId));

        return await SaveAsync(checklist);
    }

    [McpServerTool(Name = "lanyard_checklists_set_archived", Title = "Archive or restore a checklist", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Archives a checklist, so staff no longer see it, or restores it. Its history stays.")]
    public async Task<ChecklistInfo> SetArchivedAsync(Guid checklistId, [Description("true to archive, false to restore")] bool archived)
    {
        AgentCaller.Unwrap(await checklists.SetArchivedAsync(await caller.GetScopeAsync(), checklistId, archived, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(checklistId));
    }

    [McpServerTool(Name = "lanyard_checklists_add_task", Title = "Add a checklist task", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a task to the end of a checklist.")]
    public async Task<ChecklistInfo> AddTaskAsync(
        Guid checklistId,
        string title,
        [Description("How to do it.")] string? detail = null,
        [Description("Tick, TickWithNote or Number (a reading).")] string answer = "Tick",
        [Description("For Number, for example °C.")] string? unit = null,
        [Description("Lowest acceptable reading.")] decimal? lowestReading = null,
        [Description("Highest acceptable reading.")] decimal? highestReading = null,
        [Description("What a reading outside the range does: None, AlertOnly, or AlertAndNotify to push it to managers too.")] string readingAlert = "AlertAndNotify")
    {
        ChecklistTask task = new()
        {
            ChecklistId = checklistId,
            Title = title,
            Detail = detail,
            Response = AgentCaller.ParseEnum<ChecklistResponse>(answer, nameof(answer)),
            Unit = unit,
            MinReading = lowestReading,
            MaxReading = highestReading,
            ReadingAlert = AgentCaller.ParseEnum<ChecklistReadingAlert>(readingAlert, nameof(readingAlert))
        };

        return await SaveTaskAsync(task);
    }

    [McpServerTool(Name = "lanyard_checklists_update_task", Title = "Change a checklist task", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a task. Only what you pass is changed; an empty string clears the detail or unit. Past days keep the task as it was.")]
    public async Task<ChecklistInfo> UpdateTaskAsync(
        Guid checklistId,
        Guid taskId,
        string? title = null,
        string? detail = null,
        [Description("Tick, TickWithNote or Number")] string? answer = null,
        string? unit = null,
        decimal? lowestReading = null,
        decimal? highestReading = null,
        [Description("Remove the old range first. Pass a new end as well to keep one.")] bool clearRange = false,
        [Description("None, AlertOnly or AlertAndNotify")] string? readingAlert = null)
    {
        ChecklistTask task = (await LoadAsync(checklistId)).Tasks.FirstOrDefault(x => x.Id == taskId)
            ?? throw new McpException("That task isn't on this checklist.");

        // On its own, so the save doesn't carry the rest of the checklist with it.
        ChecklistTask changed = new()
        {
            Id = task.Id,
            ChecklistId = checklistId,
            Title = title ?? task.Title,
            Detail = AgentText.Change(detail, task.Detail),
            Response = answer is null ? task.Response : AgentCaller.ParseEnum<ChecklistResponse>(answer, nameof(answer)),
            Unit = AgentText.Change(unit, task.Unit),
            MinReading = lowestReading ?? (clearRange ? null : task.MinReading),
            MaxReading = highestReading ?? (clearRange ? null : task.MaxReading),
            ReadingAlert = readingAlert is null ? task.ReadingAlert : AgentCaller.ParseEnum<ChecklistReadingAlert>(readingAlert, nameof(readingAlert))
        };

        return await SaveTaskAsync(changed);
    }

    [McpServerTool(Name = "lanyard_checklists_remove_task", Title = "Remove a checklist task", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes a task off a checklist. Past days still show it, but it can't be put back; you'd add it again.")]
    public async Task<ChecklistInfo> RemoveTaskAsync(Guid checklistId, Guid taskId)
    {
        await RequireTaskAsync(checklistId, taskId);
        AgentCaller.Unwrap(await checklists.RemoveTaskAsync(await caller.GetScopeAsync(), taskId, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(checklistId));
    }

    [McpServerTool(Name = "lanyard_checklists_move_task", Title = "Move a checklist task", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Moves a task one place up or down its checklist.")]
    public async Task<ChecklistInfo> MoveTaskAsync(Guid checklistId, Guid taskId, [Description("true for up, false for down")] bool up)
    {
        await RequireTaskAsync(checklistId, taskId);
        AgentCaller.Unwrap(await checklists.MoveTaskAsync(await caller.GetScopeAsync(), taskId, up ? -1 : 1, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(checklistId));
    }

    private async Task<Checklist> LoadAsync(Guid checklistId) => AgentCaller.Unwrap(await checklists.GetChecklistAsync(await caller.GetScopeAsync(), checklistId));

    private async Task RequireTaskAsync(Guid checklistId, Guid taskId)
    {
        if (!(await LoadAsync(checklistId)).Tasks.Any(x => x.Id == taskId))
        {
            throw new McpException("That task isn't on this checklist.");
        }
    }

    private async Task<ChecklistInfo> SaveAsync(Checklist checklist)
    {
        Checklist saved = AgentCaller.Unwrap(await checklists.SaveChecklistAsync(await caller.GetScopeAsync(), checklist, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(saved.Id));
    }

    private async Task<ChecklistInfo> SaveTaskAsync(ChecklistTask task)
    {
        AgentCaller.Unwrap(await checklists.SaveTaskAsync(await caller.GetScopeAsync(), task, await caller.GetUserIdAsync()));

        return Describe(await LoadAsync(task.ChecklistId));
    }

    private static ChecklistDays ParseDays(string[] days) =>
        days.Aggregate(ChecklistDays.None, (all, day) => all | AgentCaller.ParseEnum<ChecklistDays>(day, nameof(days)));

    private static ChecklistInfo Describe(Checklist x) => new(
        x.Id, x.LocationId, x.Name, x.Description, x.Days.ToString(), x.OnlyWhenOpen, x.DueRule.ToString(), x.DueOffsetMinutes, x.DueTime?.ToString("HH:mm"),
        x.StaffPositionId, x.StaffPosition?.Name, !x.IsActive,
        [.. x.Tasks.Select(t => new ChecklistTaskInfo(t.Id, t.Title, t.Detail, t.Response.ToString(), t.Unit, t.MinReading, t.MaxReading, t.ReadingAlert.ToString()))]);
}
