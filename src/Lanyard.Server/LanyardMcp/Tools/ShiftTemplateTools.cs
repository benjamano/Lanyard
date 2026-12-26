using System.ComponentModel;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record TemplatePerson(string UserId, string Name);

public record TemplatePosition(Guid PositionId, string? Position, int People, List<TemplatePerson> Regulars);

public record TemplateInfo(
    Guid Id, string Name, string Day, string StartTime, string EndTime, int BreakMinutes, string Runs, string? From, string? Until, bool Archived, List<TemplatePosition> Positions);

public record TemplateList(int LocationId, int SuggestionsWaiting, List<TemplateInfo> Templates);

public record TemplateStaff(string UserId, string Name, List<Guid> PositionIds);

public record TemplatePositionInput(
    [property: Description("From lanyard_positions_list.")] Guid PositionId,
    [property: Description("How many people. 0 for a position only parties and hires add to.")] int People,
    [property: Description("User ids of the people who usually work it, first choice first. From lanyard_rota_template_staff.")] List<string>? RegularUserIds = null);

public record LearnedTemplateInfo(string Key, string Status, string Name, string Day, string StartTime, string EndTime, int BreakMinutes, List<TemplatePosition> Positions, List<string> Changes);

public record LearnedHireInfo(string Key, string HireKind, string Position, int ExtraStaff, int HiresSeen, bool AlreadySet);

public record LearnedInfo(string From, string To, int ShiftsRead, int? MatchPercent, List<LearnedTemplateInfo> Templates, List<LearnedHireInfo> PrivateHireStaffing);

public record HolidayInfo(Guid? Id, string Name, string Kind, string From, string To, string Effect);

// The Shift templates, Learn from the rota, and Holidays pages.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class ShiftTemplateTools(
    IShiftTemplateService templates, ITemplateLearningService learning, IRotaHolidayService holidays, AgentCaller caller, TimeProvider timeProvider,
    ILogger<ShiftTemplateTools> logger)
{
    [McpServerTool(Name = "lanyard_rota_templates_list", Title = "Shift templates", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The shift templates Auto-build makes the rota from. suggestionsWaiting is how many changes Lanyard has suggested: see lanyard_rota_templates_learn.")]
    public async Task<TemplateList> ListAsync(bool includeArchived = false, [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        List<ShiftTemplate> found = AgentCaller.Unwrap(await templates.GetTemplatesAsync(await caller.GetScopeAsync(), location, includeArchived));
        Dictionary<string, string> names = await NamesAsync(location);
        TemplateSuggestionRun? waiting = AgentCaller.Unwrap(await learning.GetOpenSuggestionsAsync(await caller.GetScopeAsync(), location));

        return new TemplateList(location, waiting?.Suggestions ?? 0, [.. found.Select(x => Describe(x, names))]);
    }

    [McpServerTool(Name = "lanyard_rota_template_staff", Title = "Staff for shift templates", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The people at a location and the positions each can work, for choosing a template's regulars.")]
    public async Task<List<TemplateStaff>> StaffAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        List<RegularCandidate> people = AgentCaller.Unwrap(await templates.GetRegularCandidatesAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId)));

        return [.. people.Select(x => new TemplateStaff(x.UserId, x.Name, [.. x.Positions]))];
    }

    [McpServerTool(Name = "lanyard_rota_template_add", Title = "Add a shift template", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a shift template for one day of the week. It adds nothing to the rota until Auto-build is run.")]
    public async Task<TemplateInfo> AddAsync(
        string name,
        [Description("For example Monday.")] string day,
        [Description("HH:mm")] string startTime,
        [Description("HH:mm. At or before the start means the next day.")] string endTime,
        List<TemplatePositionInput> positions,
        int breakMinutes = 0,
        [Description("EveryWeek, TermTimeOnly or SchoolHolidaysOnly")] string runs = "EveryWeek",
        [Description("First day it applies, yyyy-MM-dd.")] string? from = null,
        [Description("Last day it applies, yyyy-MM-dd.")] string? until = null,
        [Description("Leave out for your current location.")] int? locationId = null) =>
        await SaveAsync(new ShiftTemplate
        {
            // The service sets the company from the location.
            CompanyId = 0,
            LocationId = await caller.ResolveLocationAsync(locationId),
            Name = name,
            DayOfWeek = AgentCaller.ParseEnum<DayOfWeek>(day, nameof(day)),
            StartTime = AgentCaller.ParseTime(startTime, nameof(startTime)),
            EndTime = AgentCaller.ParseTime(endTime, nameof(endTime)),
            BreakMinutes = breakMinutes,
            Runs = AgentCaller.ParseEnum<TemplateRuns>(runs, nameof(runs)),
            EffectiveFrom = ToolFormat.OptionalDay(from, null, nameof(from)),
            EffectiveTo = ToolFormat.OptionalDay(until, null, nameof(until)),
            Slots = ToSlots(positions)
        });

    [McpServerTool(Name = "lanyard_rota_template_update", Title = "Change a shift template", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a shift template. Only what you pass is changed, but positions replaces the whole list. Shifts already made from it stay as they are.")]
    public async Task<TemplateInfo> UpdateAsync(
        Guid templateId,
        string? name = null,
        string? day = null,
        [Description("HH:mm")] string? startTime = null,
        [Description("HH:mm")] string? endTime = null,
        [Description("The full list. Leave out to keep it.")] List<TemplatePositionInput>? positions = null,
        int? breakMinutes = null,
        [Description("EveryWeek, TermTimeOnly or SchoolHolidaysOnly")] string? runs = null,
        [Description("yyyy-MM-dd. An empty string removes it.")] string? from = null,
        [Description("yyyy-MM-dd. An empty string removes it.")] string? until = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        ShiftTemplate template = await FindAsync(templateId, locationId);
        template.Name = name ?? template.Name;
        template.DayOfWeek = day is null ? template.DayOfWeek : AgentCaller.ParseEnum<DayOfWeek>(day, nameof(day));
        template.StartTime = startTime is null ? template.StartTime : AgentCaller.ParseTime(startTime, nameof(startTime));
        template.EndTime = endTime is null ? template.EndTime : AgentCaller.ParseTime(endTime, nameof(endTime));
        template.BreakMinutes = breakMinutes ?? template.BreakMinutes;
        template.Runs = runs is null ? template.Runs : AgentCaller.ParseEnum<TemplateRuns>(runs, nameof(runs));
        template.EffectiveFrom = ToolFormat.OptionalDay(from, template.EffectiveFrom, nameof(from));
        template.EffectiveTo = ToolFormat.OptionalDay(until, template.EffectiveTo, nameof(until));
        template.Slots = positions is null ? template.Slots : ToSlots(positions);

        return await SaveAsync(template);
    }

    [McpServerTool(Name = "lanyard_rota_template_set_archived", Title = "Archive or restore a shift template", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Archives a shift template so Auto-build stops using it, or restores one. Shifts already made from it stay on the rota.")]
    public async Task<bool> SetArchivedAsync(Guid templateId, [Description("true to archive, false to restore")] bool archived) =>
        AgentCaller.Unwrap(await templates.SetArchivedAsync(await caller.GetScopeAsync(), templateId, archived, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_templates_learn", Title = "Suggest templates from past rotas", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Works out shift templates and private hire staffing from the last weeks of published rota. Slow. Nothing is saved: pass the keys you want to lanyard_rota_templates_apply_learned.")]
    public async Task<LearnedInfo> LearnAsync(
        [Description("Weeks to look back, 2 to 26.")] int weeks = ITemplateLearningService.MonthlyWeeks,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        TemplateLearningResult found = await LearnFromAsync(weeks, await caller.ResolveLocationAsync(locationId));

        return new LearnedInfo(ToolFormat.Date(found.From), ToolFormat.Date(found.To), found.ShiftsRead, found.Check?.MatchPercent,
            [.. found.Templates.Select(x => new LearnedTemplateInfo(x.Key, x.Status.ToString(), x.Name, x.DayOfWeek.ToString(), ToolFormat.Time(x.StartTime), ToolFormat.Time(x.EndTime),
                x.BreakMinutes, [.. x.Lines.Select(l => new TemplatePosition(l.StaffPositionId, l.PositionName, l.Headcount, [.. l.Regulars.Select(r => new TemplatePerson(r.UserId, r.Name))]))], x.Changes))],
            [.. found.HireStaffing.Select(x => new LearnedHireInfo(x.Key, x.HireKind.ToString(), x.PositionName, x.Count, x.HiresSeen, x.AlreadySet))]);
    }

    [McpServerTool(Name = "lanyard_rota_templates_apply_learned", Title = "Save suggested templates", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Saves suggestions from lanyard_rota_templates_learn, changing the templates they match. Use the same weeks. Returns how many were saved.")]
    public async Task<int> ApplyLearnedAsync(
        [Description("Keys of the templates and private hire staffing to save.")] List<string> keys,
        [Description("The weeks you gave lanyard_rota_templates_learn.")] int weeks = ITemplateLearningService.MonthlyWeeks,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        // Worked out again rather than taken from the agent, so only real suggestions can be saved.
        TemplateLearningResult found = await LearnFromAsync(weeks, location);
        List<LearnedTemplate> chosen = [.. found.Templates.Where(x => keys.Contains(x.Key))];
        List<LearnedHireStaffing> hires = [.. found.HireStaffing.Where(x => keys.Contains(x.Key))];

        if (chosen.Count + hires.Count != keys.Distinct().Count() || keys.Count == 0)
        {
            throw new McpException("One of those keys isn't a suggestion for those weeks. Call lanyard_rota_templates_learn again.");
        }

        int saved = AgentCaller.Unwrap(await learning.ApplyAsync(await caller.GetScopeAsync(), location, chosen, hires, await caller.GetUserIdAsync()));
        // As on the page: the month's suggestions have now been dealt with.
        Result<bool> dismissed = await learning.DismissSuggestionsAsync(await caller.GetScopeAsync(), location, await caller.GetUserIdAsync());

        // Not a failed call: the templates are saved, and saying otherwise would have them saved again.
        if (!dismissed.IsSuccess)
        {
            logger.LogWarning("Saved suggested templates for location {LocationId} but couldn't dismiss the suggestions: {Error}", location, dismissed.Error);
        }

        return saved;
    }

    [McpServerTool(Name = "lanyard_rota_templates_dismiss_suggestions", Title = "Dismiss template suggestions", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Dismisses this month's shift template suggestions for a location.")]
    public async Task<bool> DismissAsync([Description("Leave out for your current location.")] int? locationId = null) =>
        AgentCaller.Unwrap(await learning.DismissSuggestionsAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_holidays_list", Title = "Rota holidays", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("School holidays, bank holidays and closed days on the rota, and the bank holidays up to the end of next year that haven't been added.")]
    public async Task<HolidayList> HolidaysAsync(bool includePast = false, [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        (DateOnly today, DateOnly endOfNextYear) = Dates;

        return new HolidayList(location,
            [.. AgentCaller.Unwrap(await holidays.GetHolidaysAsync(await caller.GetScopeAsync(), location, includePast ? null : today)).Select(Describe)],
            [.. AgentCaller.Unwrap(await holidays.GetMissingBankHolidaysAsync(await caller.GetScopeAsync(), location, today, endOfNextYear)).Select(x => Describe(x) with { Id = null })]);
    }

    [McpServerTool(Name = "lanyard_rota_holiday_save", Title = "Add or change a rota holiday", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a holiday or closed day, or changes one if you give holidayId. Only what you pass is changed. It affects Auto-build, not shifts already on the rota.")]
    public async Task<HolidayInfo> SaveHolidayAsync(
        [Description("Leave out to add one.")] Guid? holidayId = null,
        [Description("Needed when adding.")] string? name = null,
        [Description("SchoolHoliday, BankHoliday or Closed. Needed when adding.")] string? kind = null,
        [Description("yyyy-MM-dd. Needed when adding.")] string? from = null,
        [Description("yyyy-MM-dd. Leave out for one day, or to keep the same number of days when you change one.")] string? to = null,
        [Description("Bank holidays only: the day it's staffed like, for example Sunday.")] string? staffedLike = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        RotaHoliday holiday;

        if (holidayId is Guid id)
        {
            holiday = AgentCaller.Unwrap(await holidays.GetHolidaysAsync(await caller.GetScopeAsync(), location)).FirstOrDefault(x => x.Id == id)
                ?? throw new McpException("There is no such holiday at this location. Call lanyard_rota_holidays_list.");
        }
        else
        {
            if (name is null || kind is null || from is null)
            {
                throw new McpException("Give a name, a kind and the first day to add a holiday.");
            }

            DateOnly first = AgentCaller.ParseDate(from, nameof(from));
            holiday = new RotaHoliday { CompanyId = 0, LocationId = location, Name = name, StartDate = first, EndDate = first };
        }

        holiday.Name = name ?? holiday.Name;
        holiday.Kind = kind is null ? holiday.Kind : AgentCaller.ParseEnum<RotaHolidayKind>(kind, nameof(kind));
        int extraDays = holiday.EndDate.DayNumber - holiday.StartDate.DayNumber;
        holiday.StartDate = from is null ? holiday.StartDate : AgentCaller.ParseDate(from, nameof(from));
        holiday.EndDate = to is null ? holiday.StartDate.AddDays(extraDays) : AgentCaller.ParseDate(to, nameof(to));
        holiday.StaffLike = staffedLike is null ? holiday.StaffLike : AgentCaller.ParseEnum<DayOfWeek>(staffedLike, nameof(staffedLike));

        return Describe(AgentCaller.Unwrap(await holidays.SaveHolidayAsync(await caller.GetScopeAsync(), holiday, await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_rota_holiday_remove", Title = "Remove a rota holiday", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes a holiday or closed day. Auto-build then treats it as an ordinary day. Shifts already on the rota stay.")]
    public async Task<bool> RemoveHolidayAsync(Guid holidayId) =>
        AgentCaller.Unwrap(await holidays.RemoveHolidayAsync(await caller.GetScopeAsync(), holidayId, await caller.GetUserIdAsync()));

    [McpServerTool(Name = "lanyard_rota_holidays_add_bank_holidays", Title = "Add bank holidays", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds the England and Wales bank holidays up to the end of next year that aren't there yet, staffed like a Sunday. Returns how many were added.")]
    public async Task<int> AddBankHolidaysAsync([Description("Leave out for your current location.")] int? locationId = null) =>
        AgentCaller.Unwrap(await holidays.AddBankHolidaysAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), Dates.Today, Dates.EndOfNextYear, await caller.GetUserIdAsync()));

    private (DateOnly Today, DateOnly EndOfNextYear) Dates
    {
        get
        {
            DateOnly today = RotaTime.Today(timeProvider.GetUtcNow().UtcDateTime);

            return (today, new DateOnly(today.Year + 1, 12, 31));
        }
    }

    private async Task<TemplateLearningResult> LearnFromAsync(int weeks, int location) =>
        weeks is >= ITemplateLearningService.MinWeeks and <= ITemplateLearningService.MaxWeeks
            ? AgentCaller.Unwrap(await learning.LearnAsync(await caller.GetScopeAsync(), location, weeks))
            : throw new McpException($"weeks must be between {ITemplateLearningService.MinWeeks} and {ITemplateLearningService.MaxWeeks}.");

    private async Task<ShiftTemplate> FindAsync(Guid templateId, int? locationId) =>
        AgentCaller.Unwrap(await templates.GetTemplatesAsync(await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), includeArchived: true)).FirstOrDefault(x => x.Id == templateId)
            ?? throw new McpException("There is no such shift template at this location. Call lanyard_rota_templates_list.");

    private async Task<TemplateInfo> SaveAsync(ShiftTemplate template)
    {
        ShiftTemplate saved = AgentCaller.Unwrap(await templates.SaveTemplateAsync(await caller.GetScopeAsync(), template, await caller.GetUserIdAsync()));

        return Describe(await FindAsync(saved.Id, saved.LocationId), await NamesAsync(saved.LocationId));
    }

    private async Task<Dictionary<string, string>> NamesAsync(int location) =>
        AgentCaller.Unwrap(await templates.GetRegularCandidatesAsync(await caller.GetScopeAsync(), location)).ToDictionary(x => x.UserId, x => x.Name);

    private static List<ShiftTemplateSlot> ToSlots(List<TemplatePositionInput> positions) =>
        [.. positions.Select(x => new ShiftTemplateSlot
        {
            ShiftTemplateId = Guid.Empty,
            StaffPositionId = x.PositionId,
            Headcount = x.People,
            Regulars = [.. (x.RegularUserIds ?? []).Select((userId, order) => new ShiftTemplateSlotRegular { ShiftTemplateSlotId = Guid.Empty, UserId = userId, SortOrder = order })]
        })];

    private static TemplateInfo Describe(ShiftTemplate x, Dictionary<string, string> names) => new(
        x.Id, x.Name, x.DayOfWeek.ToString(), ToolFormat.Time(x.StartTime), ToolFormat.Time(x.EndTime), x.BreakMinutes, x.Runs.ToString(),
        ToolFormat.OptionalDate(x.EffectiveFrom), ToolFormat.OptionalDate(x.EffectiveTo), !x.IsActive,
        [.. x.Slots.Select(s => new TemplatePosition(s.StaffPositionId, s.StaffPosition?.Name, s.Headcount,
            [.. s.Regulars.OrderBy(r => r.SortOrder).Select(r => new TemplatePerson(r.UserId, names.GetValueOrDefault(r.UserId, "No longer at this location")))]))]);

    private static HolidayInfo Describe(RotaHoliday x) => new(x.Id, x.Name, x.Kind.ToString(), ToolFormat.Date(x.StartDate), ToolFormat.Date(x.EndDate), RotaHolidayRules.Effect(x));
}

public record HolidayList(int LocationId, List<HolidayInfo> Holidays, List<HolidayInfo> BankHolidaysNotAdded);
