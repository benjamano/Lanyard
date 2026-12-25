using System.ComponentModel;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record RotaShift(
    Guid Id, string? UserId, Guid? PositionId, string? Position, string Date, string StartTime, string EndTime, int BreakMinutes, decimal PaidHours,
    string? Notes, string State, List<string> MissingTraining, int PeopleAsking);

public record RotaTimeOff(string Type, string From, string To, string Status);

public record RotaPerson(string UserId, string Name, string? Position, bool WorksHere, bool IsYoungWorker, List<RotaShift> Shifts, List<RotaTimeOff> TimeOff, List<string> CantWork, List<string> Warnings);

public record RotaView(int LocationId, string From, string To, int UnpublishedChanges, List<string> Holidays, List<RotaPerson> People, List<RotaShift> OpenShifts);

public record ShiftSaved(RotaShift Shift, List<string> Warnings);

public record RotaCopied(int Copied, List<string> Skipped);

public record RotaPublished(int Shifts, int PeopleTold, int OpenShiftsAnnounced, int ShiftsMissingTraining);

public record SuggestedPerson(string UserId, string Name, decimal WeekHoursWithThisShift, List<string> Reasons, List<string> Cautions);

public record NotSuggestedPerson(string UserId, string Name, string Why);

public record WhoCouldWork(List<SuggestedPerson> Suggested, List<NotSuggestedPerson> CantWork);

public record AutoBuildShift(string For, string Date, string StartTime, string EndTime, string Position, string? Person, string? Why);

public record AutoBuildAnswer(bool Saved, int AlreadyCovered, List<AutoBuildShift> Added, List<AutoBuildShift> Removed, List<string> Warnings, List<string> Holidays);

public record WorkingToday(string UserId, string Name, string? Position, string? StartTime, string? EndTime, string Status, bool ClockedIn);

// The Rota page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class RotaTools(
    IRotaService rota, IRotaAutoBuildService autoBuild, IShiftSuggestionService suggestions, IShiftClaimService claims, ITimeEntryService time,
    IStaffPositionService positions, AgentCaller caller)
{
    // A month on the rota page is up to six whole weeks.
    private const int MaxDays = 42;

    [McpServerTool(Name = "lanyard_rota_get", Title = "Rota", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The rota between two dates (up to 42 days): each person's shifts, time off, times they can't work and contract warnings, and the open shifts. "
        + "State is Draft or Changed until published, and staff don't see it until then. An end time at or before the start is the next day.")]
    public async Task<RotaView> GetAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd")] string? to = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);
        RotaRangeView view = await LoadAsync(await caller.ResolveLocationAsync(locationId), first, last);

        return new RotaView(view.LocationId, ToolFormat.Date(first), ToolFormat.Date(last), view.UnpublishedChangeCount,
            [.. view.Holidays.Select(x => $"{ToolFormat.Date(x.StartDate)} to {ToolFormat.Date(x.EndDate)}: {x.Name}, {RotaHolidayRules.Effect(x)}")],
            [.. view.Rows.Select(row => new RotaPerson(
                row.User.Id, row.DisplayName, row.PrimaryPosition?.StaffPosition?.Name, row.IsLocationMember, row.IsYoungWorker,
                [.. row.Shifts.Select(x => Describe(x, view))],
                [.. row.TimeOff.Select(x => new RotaTimeOff(x.TimeOffType?.Name ?? "Time off", ToolFormat.Date(x.StartDate), ToolFormat.Date(x.EndDate), x.Status.ToString()))],
                [.. row.Availability.Where(x => x.Kind == AvailabilityKind.Unavailable).Select(StaffAvailabilityRules.Describe)],
                [.. row.Warnings.Select(x => $"Week of {ToolFormat.Date(x.WeekStart)}: {x.Message}")]))],
            [.. view.OpenShifts.Select(x => Describe(x, view))]);
    }

    [McpServerTool(Name = "lanyard_rota_shift_add", Title = "Add a shift", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a draft shift. Nobody is told until the rota is published. Leave out userId for an open shift. Read the warnings and pass them on: time off, "
        + "missing training and young worker limits don't stop the shift being saved.")]
    public async Task<ShiftSaved> AddAsync(
        [Description("yyyy-MM-dd")] string date,
        [Description("HH:mm")] string startTime,
        [Description("HH:mm. At or before the start means the next day.")] string endTime,
        [Description("From lanyard_rota_get or lanyard_people_list.")] string? userId = null,
        [Description("From lanyard_positions_list. Leave out for the person's main position.")] Guid? positionId = null,
        int breakMinutes = 0,
        [Description("The person sees this once it's published.")] string? notes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        (DateTime start, DateTime end) = ToolFormat.Times(AgentCaller.ParseDate(date, nameof(date)), AgentCaller.ParseTime(startTime, nameof(startTime)), AgentCaller.ParseTime(endTime, nameof(endTime)));

        if (positionId is null && userId is not null)
        {
            await caller.RequirePersonAsync(userId);
            positionId = AgentCaller.Unwrap(await positions.GetPrimaryPositionsForUsersAsync([userId])).GetValueOrDefault(userId)?.StaffPositionId;
        }

        return await SaveAsync(new Shift
        {
            LocationId = location,
            UserId = userId,
            StaffPositionId = positionId,
            StartUtc = start,
            EndUtc = end,
            BreakMinutes = breakMinutes,
            Notes = notes,
            CreateByUserId = await caller.GetUserIdAsync()
        });
    }

    [McpServerTool(Name = "lanyard_rota_shift_update", Title = "Change a shift", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a shift. Only what you pass is changed. A published shift shows as changed until the rota is published again, which tells the person. "
        + "Giving a published shift to someone else makes a new draft with a new id.")]
    public async Task<ShiftSaved> UpdateAsync(
        Guid shiftId,
        [Description("The day the shift is on now, yyyy-MM-dd.")] string currentDate,
        [Description("Move it to this day, yyyy-MM-dd. The times stay the same.")] string? newDate = null,
        [Description("HH:mm")] string? startTime = null,
        [Description("HH:mm")] string? endTime = null,
        [Description("An empty string makes it an open shift.")] string? userId = null,
        Guid? positionId = null,
        int? breakMinutes = null,
        [Description("An empty string removes the notes.")] string? notes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        Shift shift = await FindAsync(shiftId, currentDate, locationId);
        DateOnly day = newDate is null ? RotaTime.LocalDate(shift.StartUtc) : AgentCaller.ParseDate(newDate, nameof(newDate));
        (DateTime start, DateTime end) = ToolFormat.Times(day,
            startTime is null ? RotaTime.LocalTime(shift.StartUtc) : AgentCaller.ParseTime(startTime, nameof(startTime)),
            endTime is null ? RotaTime.LocalTime(shift.EndUtc) : AgentCaller.ParseTime(endTime, nameof(endTime)));

        return await SaveAsync(new Shift
        {
            Id = shift.Id,
            LocationId = shift.LocationId,
            UserId = ToolFormat.Text(userId, shift.UserId),
            StaffPositionId = positionId ?? shift.StaffPositionId,
            StartUtc = start,
            EndUtc = end,
            BreakMinutes = breakMinutes ?? shift.BreakMinutes,
            Notes = ToolFormat.Text(notes, shift.Notes),
            CreateByUserId = shift.CreateByUserId
        });
    }

    [McpServerTool(Name = "lanyard_rota_shift_remove", Title = "Remove a shift", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes a shift off the rota. If it was published, the person is told when the rota is next published.")]
    public async Task<bool> RemoveAsync(Guid shiftId) =>
        AgentCaller.Unwrap(await rota.DeleteShiftAsync(await caller.GetScopeAsync(), shiftId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_shift_release", Title = "Take someone off a published shift", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("For when someone can't come in: takes them off an upcoming published shift and opens it up. They and everyone who could cover it are told straight away.")]
    public async Task<bool> ReleaseAsync(Guid shiftId) =>
        AgentCaller.Unwrap(await claims.ReleaseShiftAsync(await caller.GetScopeAsync(), shiftId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_who_could_work", Title = "Who could work a shift", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who could work a shift, best first, and who can't and why. Describe a shift that isn't on the rota yet, or give shiftId and its date.")]
    public async Task<WhoCouldWork> WhoCouldWorkAsync(
        [Description("yyyy-MM-dd")] string date,
        [Description("A shift that's already on the rota.")] Guid? shiftId = null,
        [Description("HH:mm. Needed without shiftId.")] string? startTime = null,
        [Description("HH:mm. Needed without shiftId.")] string? endTime = null,
        Guid? positionId = null,
        int breakMinutes = 0,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        Shift shift;

        if (shiftId is Guid id)
        {
            shift = await FindAsync(id, date, locationId);
        }
        else
        {
            (DateTime start, DateTime end) = ToolFormat.Times(AgentCaller.ParseDate(date, nameof(date)),
                AgentCaller.ParseTime(startTime ?? string.Empty, nameof(startTime)), AgentCaller.ParseTime(endTime ?? string.Empty, nameof(endTime)));
            shift = new Shift
            {
                LocationId = await caller.ResolveLocationAsync(locationId),
                StaffPositionId = positionId,
                StartUtc = start,
                EndUtc = end,
                BreakMinutes = breakMinutes,
                CreateByUserId = await caller.GetUserIdAsync()
            };
        }

        ShiftSuggestions found = AgentCaller.Unwrap(await suggestions.SuggestAsync(await caller.GetScopeAsync(), shift));

        return new WhoCouldWork(
            [.. found.Ranked.Select(x => new SuggestedPerson(x.UserId, x.DisplayName, x.WeekHoursAfter, [.. x.Positives.Select(r => r.Text)], [.. x.Cautions.Select(r => r.Text)]))],
            [.. found.NotSuggested.Select(x => new NotSuggestedPerson(x.UserId, x.DisplayName, x.ExcludedReason ?? "They can't work it."))]);
    }

    [McpServerTool(Name = "lanyard_rota_copy", Title = "Copy an earlier rota", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Copies the shifts from earlier weeks into these dates as drafts. Shifts that would overlap, or for people who have left, are skipped.")]
    public async Task<RotaCopied> CopyAsync(
        [Description("First day to fill, yyyy-MM-dd.")] string from,
        [Description("Last day to fill, yyyy-MM-dd, up to 42 days.")] string to,
        [Description("How many weeks earlier to copy from: 1 for last week, 4 for last month.")] int weeksEarlier = 1,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);

        if (weeksEarlier is < 1 or > 52)
        {
            throw new McpException("weeksEarlier must be between 1 and 52.");
        }

        CopyRangeResult result = AgentCaller.Unwrap(await rota.CopyRangeAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last, weeksEarlier * 7, await caller.GetUserIdAsync()));

        return new RotaCopied(result.Copied, result.Skipped);
    }

    [McpServerTool(Name = "lanyard_rota_publish", Title = "Publish the rota", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Publishes every draft, change and removal between these dates. Everyone affected is notified straight away and it can't be unsent, "
        + "so check with the person you work for first.")]
    public async Task<RotaPublished> PublishAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd, up to 42 days.")] string to,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);
        PublishResult result = AgentCaller.Unwrap(await rota.PublishRangeAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last, await caller.GetUserIdAsync()));

        return new RotaPublished(result.ShiftCount, result.PeopleAffected, result.OpenedShifts.Count, result.ShiftsMissingTraining);
    }

    [McpServerTool(Name = "lanyard_rota_auto_build_preview", Title = "Preview Auto-build", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What Auto-build would add to the rota from the shift templates and booked parties. Nothing is saved.")]
    public async Task<AutoBuildAnswer> AutoBuildPreviewAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd, up to 42 days.")] string to,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);

        return Describe(AgentCaller.Unwrap(await autoBuild.PreviewAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last)), saved: false);
    }

    [McpServerTool(Name = "lanyard_rota_auto_build_apply", Title = "Run Auto-build", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Runs Auto-build and saves its shifts as drafts. It also takes off drafts it made for parties that have since been cancelled or moved. Nobody is told until you publish.")]
    public async Task<AutoBuildAnswer> AutoBuildApplyAsync(
        [Description("yyyy-MM-dd")] string from,
        [Description("yyyy-MM-dd, up to 42 days.")] string to,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        (DateOnly first, DateOnly last) = ToolFormat.Range(from, to, MaxDays);

        return Describe(AgentCaller.Unwrap(await autoBuild.ApplyAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last, await caller.GetUserIdAsync())), saved: true);
    }

    [McpServerTool(Name = "lanyard_rota_today", Title = "Who's on today", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Who is working today, who has finished and who is clocked in.")]
    public async Task<List<WorkingToday>> TodayAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        List<DayBoardEntry> board = AgentCaller.Unwrap(await time.GetDayBoardAsync(await caller.ResolveLocationAsync(locationId)));

        return [.. board.Select(x => new WorkingToday(x.UserId, x.DisplayName, x.PositionName, ToolFormat.OptionalTime(x.StartUtc), ToolFormat.OptionalTime(x.EndUtc), x.Status.ToString(), x.IsClockedIn))];
    }

    private async Task<RotaRangeView> LoadAsync(int locationId, DateOnly from, DateOnly to) =>
        AgentCaller.Unwrap(await rota.GetRangeViewAsync(await caller.GetScopeAsync(), locationId, from, to, includeAllMembers: true));

    private async Task<Shift> FindAsync(Guid shiftId, string date, int? locationId)
    {
        DateOnly day = AgentCaller.ParseDate(date, "date");
        RotaRangeView view = await LoadAsync(await caller.ResolveLocationAsync(locationId), day, day);

        return view.Rows.SelectMany(x => x.Shifts).Concat(view.OpenShifts).FirstOrDefault(x => x.Id == shiftId && x.IsActive)
            ?? throw new McpException($"There is no shift with that id on {ToolFormat.Date(day)}. Call lanyard_rota_get to find it.");
    }

    private async Task<ShiftSaved> SaveAsync(Shift shift)
    {
        ShiftSaveResult result = AgentCaller.Unwrap(await rota.SaveShiftAsync(await caller.GetScopeAsync(), shift, await caller.GetUserIdAsync()));
        DateOnly day = RotaTime.LocalDate(result.Shift.StartUtc);
        RotaRangeView view = await LoadAsync(result.Shift.LocationId, day, day);

        // Read back for the position's name and anything missing.
        Shift saved = view.Rows.SelectMany(x => x.Shifts).Concat(view.OpenShifts).FirstOrDefault(x => x.Id == result.Shift.Id) ?? result.Shift;

        return new ShiftSaved(Describe(saved, view), result.Warnings);
    }

    private static RotaShift Describe(Shift x, RotaRangeView view) => new(
        x.Id, x.UserId, x.StaffPositionId, x.StaffPosition?.Name, ToolFormat.Date(x.StartUtc), ToolFormat.Time(x.StartUtc), ToolFormat.Time(x.EndUtc), x.BreakMinutes,
        Math.Round(x.PaidHours, 2), x.Notes, x.GetState().ToString(), [.. view.TrainingGapsFor(x).Select(g => g.CourseName)], view.OpenShiftRequests.GetValueOrDefault(x.Id));

    private static AutoBuildAnswer Describe(AutoBuildResult x, bool saved) =>
        new(saved, x.AlreadyCovered, [.. x.Lines.Select(Describe)], [.. x.RemovedLines.Select(Describe)], x.WarningLines, x.HolidayLines);

    private static AutoBuildShift Describe(AutoBuildLine x) =>
        new(x.Name, ToolFormat.Date(x.Day), ToolFormat.Time(x.StartUtc), ToolFormat.Time(x.EndUtc), x.PositionName, x.DisplayName, x.Reason ?? x.WhyOpen);
}
