using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Music;
using Lanyard.Shared.Projection.Shows;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record AutomationTriggerInfo(
    [property: Description("GameStatusTransition (a game starts or ends), GameEnded (a team wins), TimeRemainingBelow, ScoreThreshold, ClientIdle, Scheduled, PartyMilestone or ButtonPress (only when a dashboard button runs it).")] string Type,
    [property: Description("GameStatusTransition: InGame when a game starts, NotStarted when it ends.")] string? GameStatus = null,
    [property: Description("ClientIdle: minutes the kiosk has to be idle.")] int? IdleMinutes = null,
    [property: Description("Scheduled: HH:mm.")] string? Time = null,
    [property: Description("Scheduled: day names. Leave out for every day.")] string[]? Days = null,
    [property: Description("TimeRemainingBelow: seconds left in the game.")] int? SecondsLeft = null,
    [property: Description("ScoreThreshold: points.")] int? Score = null,
    [property: Description("ScoreThreshold: AnyPlayer or Team.")] string? ScoreScope = null,
    [property: Description("ScoreThreshold and GameEnded: Red or Green. Leave out for any team.")] string? Team = null,
    [property: Description("PartyMilestone: the location whose parties count.")] int? PartyLocationId = null,
    [property: Description("PartyMilestone: Start, EatTime, LaserTag or End.")] string? PartyMilestone = null,
    [property: Description("PartyMilestone: minutes before it, 0 to 120.")] int? MinutesBefore = null,
    [property: Description("PartyMilestone: only parties in this room.")] string? PartyRoom = null);

public record AutomationConditionInfo(
    [property: Description("TimeWindow, DaysOfWeek, ClientGameStatus, DuringOpeningHours or PartyInProgress.")] string Type,
    [property: Description("TimeWindow: HH:mm.")] string? From = null,
    [property: Description("TimeWindow: HH:mm. Before from means past midnight.")] string? To = null,
    [property: Description("DaysOfWeek: day names.")] string[]? Days = null,
    [property: Description("ClientGameStatus: the kiosk.")] Guid? KioskId = null,
    [property: Description("DuringOpeningHours and PartyInProgress: the location.")] int? LocationId = null,
    [property: Description("PartyInProgress: only this room.")] string? Room = null,
    [property: Description("In a game, open, or party in progress: true if it must be, false if it must not.")] bool Is = true);

public record AutomationActionInfo(
    [property: Description("MusicControl, StartProjectionProgram, StopProjectionProgram, ProjectionProgramControl, DmxSceneControl or PlayAudioClip.")] string Type,
    [property: Description("The kiosk it happens on.")] Guid KioskId,
    [property: Description("MusicControl: Play or Pause. DmxSceneControl: StartScene, StopScene or StopAllScenes. ProjectionProgramControl: Start, Stop, Pause, Resume, SkipToNext or SkipToPrevious.")] string? Operation = null,
    [property: Description("MusicControl Play.")] Guid? PlaylistId = null,
    [property: Description("MusicControl Play: carry on if this playlist is already loaded.")] bool ResumeIfLoaded = false,
    [property: Description("MusicControl Play: On or Off. Leave out to leave it as it is.")] string? Shuffle = null,
    [property: Description("MusicControl Play: Off, All or One. Leave out to leave it as it is.")] string? Repeat = null,
    [property: Description("The show to start.")] Guid? ShowId = null,
    [property: Description("StartProjectionProgram: AsScreenIsSetUp, Once or LoopUntilStopped.")] string? ShowRepeat = null,
    [property: Description("StartProjectionProgram: Normal or High.")] string? ShowPriority = null,
    [property: Description("Shows: the kiosk's screen number. Leave out for its default.")] int? Screen = null,
    [property: Description("DmxSceneControl.")] Guid? SceneId = null,
    [property: Description("DmxSceneControl StartScene: stop it after this long. Leave out to run until stopped.")] double? HoldSeconds = null,
    [property: Description("PlayAudioClip.")] Guid? AudioClipId = null,
    [property: Description("What it does, in words. Ignored when saving.")] string? Description = null);

public record AutomationRuleSummary(Guid Id, string Name, bool Enabled, Guid KioskId, AutomationTriggerInfo Trigger, int Conditions, int Actions);

public record AutomationRuleList(bool AutomationOn, List<AutomationRuleSummary> Rules);

public record AutomationRuleInfo(
    Guid Id, string Name, bool Enabled, Guid KioskId, AutomationTriggerInfo Trigger, List<AutomationConditionInfo> OnlyIf, List<AutomationActionInfo> Actions, string? LastRan, bool? LastRunWorked);

public record AutomationLogAction(string? Type, bool Worked, string? Error);

public record AutomationLogEntry(Guid RuleId, string Rule, string At, string Trigger, string Result, string? SkippedBecause, bool Test, List<AutomationLogAction> Actions);

public record AutomationLog(List<AutomationLogEntry> Entries);

public record AutomationTestInfo(string Result, string? SkippedBecause, List<AutomationTestAction> Actions);

public record AutomationTestAction(string Action, bool Worked, string? Error);

public record AutomationDone(string Message);

// The Automation pages, which are for Admins only. Rules are company-filtered, and the rule service
// checks that every kiosk, playlist, show, scene, clip and location in a rule is the company's own.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class AutomationTools(IAutomationRuleService rules, IAutomationLogService log)
{
    [McpServerTool(Name = "lanyard_automation_list", Title = "List automation rules", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every automation rule and what sets it off, and whether automation as a whole is switched on.")]
    public async Task<AutomationRuleList> ListAsync() => new(
        AgentCaller.Unwrap(await rules.GetEngineEnabledAsync()),
        [.. AgentCaller.Unwrap(await rules.GetRulesAsync()).Select(x => new AutomationRuleSummary(x.Id, x.Name, x.IsEnabled, x.TriggerClientId, DescribeTrigger(x), x.Conditions.Count, x.Actions.Count))]);

    [McpServerTool(Name = "lanyard_automation_get", Title = "Get an automation rule", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One rule in full: its trigger, its only-if conditions, its actions in order, and when it last ran.")]
    public async Task<AutomationRuleInfo> GetAsync(Guid ruleId)
    {
        AutomationRule rule = await LoadAsync(ruleId);
        Dictionary<Guid, string> words = AgentCaller.Unwrap(await rules.DescribeActionsAsync(ruleId)).ToDictionary(x => x.ActionId, x => x.Text);
        AutomationRuleExecution? last = Loaded(await log.GetLatestExecutionForRuleAsync(ruleId));

        return new AutomationRuleInfo(rule.Id, rule.Name, rule.IsEnabled, rule.TriggerClientId, DescribeTrigger(rule),
            [.. ConditionRows.From(rule.Conditions).Select(Describe)],
            [.. rule.Actions.OrderBy(x => x.SortOrder).Select(x => Describe(AutomationActionRow.From(x), words.GetValueOrDefault(x.Id)))],
            AgentText.DateAndTime(last?.ExecutedAt), last?.OverallSuccess);
    }

    [McpServerTool(Name = "lanyard_automation_save_rule", Title = "Add or change an automation rule", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a rule, or changes one if you pass its id. A new rule needs a name, kiosk, trigger and at least one action, and is switched on unless you say otherwise, "
        + "so it will play music, change lights or start shows by itself. When changing a rule, only what you pass is changed; the trigger, conditions and actions are each replaced whole.")]
    public async Task<AutomationRuleInfo> SaveAsync(
        [Description("Leave out to add a new rule.")] Guid? ruleId = null,
        string? name = null,
        [Description("The kiosk the trigger watches. Scheduled, PartyMilestone and ButtonPress rules still need one, as a label.")] Guid? kioskId = null,
        AutomationTriggerInfo? trigger = null,
        [Description("All of these must be true for the rule to run. An empty list removes them.")] AutomationConditionInfo[]? onlyIf = null,
        [Description("What it does, in order.")] AutomationActionInfo[]? actions = null,
        bool? enabled = null)
    {
        AutomationRuleForm form;

        if (ruleId is Guid id)
        {
            AutomationRule saved = await LoadAsync(id);
            form = AutomationRuleForm.FromDetails(saved);
            form.Actions = [.. saved.Actions.OrderBy(x => x.SortOrder).Select(AutomationActionRow.From)];
        }
        else
        {
            form = new AutomationRuleForm();
        }

        form.Name = (name ?? form.Name).Trim();
        form.IsEnabled = enabled ?? form.IsEnabled;
        form.TriggerClientIdString = kioskId?.ToString() ?? form.TriggerClientIdString;
        form.Conditions = onlyIf is null ? form.Conditions : [.. onlyIf.Select(ReadCondition)];
        form.Actions = actions is null ? form.Actions : [.. actions.Select(ReadAction)];

        if (trigger is not null)
        {
            ReadTrigger(trigger, form);
        }

        RequireValid(form, ruleId is null && trigger is null);

        AutomationRule stored = AgentCaller.Unwrap(ruleId is Guid existing
            ? await rules.UpdateRuleAsync(form.ToRule(existing), form.IsEnabled)
            : await rules.CreateRuleAsync(form.ToRule(Guid.NewGuid())));

        return await GetAsync(stored.Id);
    }

    [McpServerTool(Name = "lanyard_automation_set_enabled", Title = "Switch a rule on or off", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Switches one automation rule on or off.")]
    public async Task<AutomationRuleInfo> SetEnabledAsync(Guid ruleId, bool enabled)
    {
        await LoadAsync(ruleId);
        AgentCaller.Unwrap(await rules.SetRuleEnabledAsync(ruleId, enabled));

        return await GetAsync(ruleId);
    }

    [McpServerTool(Name = "lanyard_automation_set_all_enabled", Title = "Switch automation on or off", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Switches all of the company's automation on or off. Off stops every one of its rules from running, at every location, until it's switched back on.")]
    public async Task<AutomationDone> SetEngineAsync(bool enabled)
    {
        AgentCaller.Unwrap(await rules.SetEngineEnabledAsync(enabled));

        return new AutomationDone(enabled ? "Automation is on." : "Automation is off.");
    }

    [McpServerTool(Name = "lanyard_automation_duplicate", Title = "Copy an automation rule", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Copies a rule. The copy is switched off until someone switches it on.")]
    public async Task<AutomationRuleInfo> DuplicateAsync(Guid ruleId) => await GetAsync(AgentCaller.Unwrap(await rules.DuplicateRuleAsync(ruleId)).Id);

    [McpServerTool(Name = "lanyard_automation_delete", Title = "Delete an automation rule", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Deletes a rule. It can't be brought back in Lanyard; switch it off instead if it might be wanted again.")]
    public async Task<AutomationDone> DeleteAsync(Guid ruleId)
    {
        AutomationRule rule = await LoadAsync(ruleId);
        AgentCaller.Unwrap(await rules.DeleteRuleAsync(ruleId));

        return new AutomationDone($"Deleted {rule.Name}.");
    }

    [McpServerTool(Name = "lanyard_automation_test", Title = "Test an automation rule", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Runs a rule's actions now, for real: music plays, lights change and shows start on the kiosks at the venue. Works even while automation is off, but not for a rule that's switched off.")]
    public async Task<AutomationTestInfo> TestAsync(Guid ruleId, [Description("Skip the run if the rule's only-if conditions aren't met right now.")] bool checkConditions = true)
    {
        await LoadAsync(ruleId);
        Dictionary<Guid, string> words = AgentCaller.Unwrap(await rules.DescribeActionsAsync(ruleId)).ToDictionary(x => x.ActionId, x => x.Text);
        AutomationTestRunResult run = AgentCaller.Unwrap(await rules.TestRunRuleAsync(ruleId, checkConditions));

        return new AutomationTestInfo(run.Skipped ? "Skipped" : run.AllPassed ? "Worked" : "Failed", run.SkipReason,
            [.. run.Actions.Select(x => new AutomationTestAction(words.GetValueOrDefault(x.ActionId, x.ActionType), x.Success, x.ErrorMessage))]);
    }

    [McpServerTool(Name = "lanyard_automation_log", Title = "Automation log", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What automation has done lately, newest first: rules that ran, failed or were skipped, and why.")]
    public async Task<AutomationLog> LogAsync(
        [Description("Only one rule's entries, from the last 200.")] Guid? ruleId = null,
        [Description("Leave out runs that worked and ones that were skipped.")] bool failuresOnly = false,
        [Description("Up to 200.")] int limit = 50)
    {
        // Filtered after loading, so a filter looks through everything the log can give.
        IEnumerable<AutomationRuleExecution> found = AgentCaller.Unwrap(await log.GetRecentExecutionsAsync(200))
            .Where(x => (ruleId is null || x.AutomationRuleId == ruleId) && (!failuresOnly || (!x.OverallSuccess && x.SkipReason is null)));

        return new AutomationLog([.. AgentText.Cap(found, limit, 200, out _).Select(x => new AutomationLogEntry(
            x.AutomationRuleId, x.RuleName, AgentText.DateAndTime(x.ExecutedAt), x.TriggerEvent,
            x.SkipReason is not null ? "Skipped" : x.OverallSuccess ? "Worked" : "Failed", x.SkipReason, x.IsTestRun,
            [.. x.ActionExecutions.Select(a => new AutomationLogAction(a.AutomationRuleAction?.ActionType, a.Success, a.ErrorMessage))]))]);
    }

    private async Task<AutomationRule> LoadAsync(Guid ruleId) =>
        Loaded(await rules.GetRuleAsync(ruleId)) is { IsActive: true } rule ? rule : throw new McpException("There is no such rule.");

    // For something that may rightly be missing, which Unwrap would call a failure.
    private static T? Loaded<T>(Result<T?> result) where T : class =>
        result.IsSuccess ? result.Data : throw new McpException(result.Error ?? "Something went wrong.");

    // The checks the rule page makes before it saves, each with something to act on.
    private static void RequireValid(AutomationRuleForm form, bool triggerMissing)
    {
        string? problem =
            string.IsNullOrWhiteSpace(form.Name) ? "The rule needs a name."
            : string.IsNullOrEmpty(form.TriggerClientIdString) ? "The rule needs a kioskId."
            : triggerMissing ? "The rule needs a trigger."
            : form.TriggerType == AutomationTriggerType.PartyMilestone && form.PartyTriggerError is string party ? party
            : !form.IsTriggerValid ? "The trigger's number must be above zero."
            : form.ConditionsError is string conditions ? conditions
            : form.Actions.Count == 0 ? "The rule needs at least one action."
            : form.Actions.Select((x, i) => x.FirstError is string error ? $"Action {i + 1}: {error}" : null).FirstOrDefault(x => x is not null);

        if (problem is not null)
        {
            throw new McpException(problem);
        }
    }

    private static void ReadTrigger(AutomationTriggerInfo trigger, AutomationRuleForm form)
    {
        AutomationTriggerType type = AgentCaller.ParseEnum<AutomationTriggerType>(trigger.Type, "trigger type");
        form.TriggerTypeString = type.ToString();

        switch (type)
        {
            case AutomationTriggerType.GameStatusTransition:
                form.TriggerEventString = OneOf(Needed(trigger.GameStatus, "gameStatus"), "gameStatus", nameof(GameStatus.InGame), nameof(GameStatus.NotStarted));
                break;
            case AutomationTriggerType.GameEnded:
                form.WinningTeamString = Optional<Team>(trigger.Team, "team") ?? AutomationRuleForm.AnyTeam;
                break;
            case AutomationTriggerType.TimeRemainingBelow:
                form.TimeRemainingSeconds = trigger.SecondsLeft;
                break;
            case AutomationTriggerType.ScoreThreshold:
                form.ScoreThreshold = trigger.Score;
                form.ScoreScopeString = Optional<AutomationScoreScope>(trigger.ScoreScope, "scoreScope") ?? nameof(AutomationScoreScope.AnyPlayer);
                form.ScoreTeamString = Optional<Team>(trigger.Team, "team") ?? AutomationRuleForm.AnyTeam;
                break;
            case AutomationTriggerType.ClientIdle:
                form.IdleThresholdMinutes = trigger.IdleMinutes;
                break;
            case AutomationTriggerType.Scheduled:
                form.ScheduledTimeOfDay = AgentCaller.ParseTime(Needed(trigger.Time, "time"), "time");
                form.ScheduledDays = ReadDays(trigger.Days);
                break;
            case AutomationTriggerType.PartyMilestone:
                form.PartyLocationIdString = trigger.PartyLocationId?.ToString() ?? string.Empty;
                form.PartyMilestoneString = AgentCaller.ParseEnum<PartyMilestone>(Needed(trigger.PartyMilestone, "partyMilestone"), "partyMilestone").ToString();
                form.PartyLeadMinutes = trigger.MinutesBefore ?? 0;
                form.PartyRoom = trigger.PartyRoom;
                break;
            case AutomationTriggerType.ButtonPress:
                break;
            default:
                throw new McpException($"{type} rules can't be made here yet.");
        }
    }

    // Dashboard widgets use the same conditions, so DashboardTools reads and describes them with these.
    internal static ConditionRow ReadCondition(AutomationConditionInfo condition)
    {
        ConditionRow row = new()
        {
            ConditionType = AgentCaller.ParseEnum<AutomationConditionType>(condition.Type, "condition type"),
            Days = ReadDays(condition.Days),
            ClientIdString = condition.KioskId?.ToString() ?? string.Empty,
            LocationIdString = condition.LocationId?.ToString() ?? string.Empty,
            Room = condition.Room,
            InGame = condition.Is,
            Open = condition.Is,
            PartyInProgress = condition.Is
        };

        if (row.ConditionType == AutomationConditionType.TimeWindow)
        {
            row.Start = AgentCaller.ParseTime(Needed(condition.From, "from"), "from");
            row.End = AgentCaller.ParseTime(Needed(condition.To, "to"), "to");
        }

        return row;
    }

    private static AutomationActionRow ReadAction(AutomationActionInfo action)
    {
        string type = OneOf(action.Type, "action type", AutomationActionTypes.MusicControl, AutomationActionTypes.StartProjectionProgram, AutomationActionTypes.StopProjectionProgram,
            AutomationActionTypes.ProjectionProgramControl, AutomationActionTypes.DmxSceneControl, AutomationActionTypes.PlayAudioClip);

        AutomationActionRow row = new()
        {
            ActionType = type,
            TargetClientIdString = action.KioskId == Guid.Empty ? string.Empty : action.KioskId.ToString(),
            PlaylistId = action.PlaylistId,
            ResumeIfLoaded = action.ResumeIfLoaded,
            Shuffle = string.IsNullOrWhiteSpace(action.Shuffle) ? string.Empty : OneOf(action.Shuffle, "shuffle", MusicControlActionExecutor.On, MusicControlActionExecutor.Off),
            Repeat = Optional<RepeatMode>(action.Repeat, "repeat") ?? string.Empty,
            ProjectionProgramIdString = action.ShowId?.ToString() ?? string.Empty,
            ShowRepeat = Optional<ShowTriggerRepeat>(action.ShowRepeat, "showRepeat") ?? nameof(ShowTriggerRepeat.AsScreenIsSetUp),
            ShowPriority = Optional<ShowTriggerPriority>(action.ShowPriority, "showPriority") ?? nameof(ShowTriggerPriority.Normal),
            DisplayIndexString = action.Screen?.ToString() ?? "default",
            SceneIdString = action.SceneId?.ToString() ?? string.Empty,
            HoldSeconds = action.HoldSeconds,
            AudioClipIdString = action.AudioClipId?.ToString() ?? string.Empty
        };

        switch (type)
        {
            case AutomationActionTypes.MusicControl:
                row.Operation = OneOf(Needed(action.Operation, "operation"), "operation", "Play", "Pause");
                break;
            case AutomationActionTypes.DmxSceneControl:
                row.DmxOperation = OneOf(Needed(action.Operation, "operation"), "operation",
                    DmxSceneControlActionExecutor.StartScene, DmxSceneControlActionExecutor.StopScene, DmxSceneControlActionExecutor.StopAllScenes);
                break;
            case AutomationActionTypes.ProjectionProgramControl:
                row.ProjectionControlOperation = OneOf(Needed(action.Operation, "operation"), "operation",
                    ProjectionProgramControlActionExecutor.Start, ProjectionProgramControlActionExecutor.Stop, ProjectionProgramControlActionExecutor.Pause,
                    ProjectionProgramControlActionExecutor.Resume, ProjectionProgramControlActionExecutor.SkipToNext, ProjectionProgramControlActionExecutor.SkipToPrevious);
                break;
        }

        return row;
    }

    private static string Needed(string? value, string name) => string.IsNullOrWhiteSpace(value) ? throw new McpException($"Say what {name} is.") : value;

    private static string OneOf(string value, string name, params string[] allowed) =>
        allowed.FirstOrDefault(x => string.Equals(x, value.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw new McpException($"{name} must be one of: {string.Join(", ", allowed)}.");

    private static string? Optional<TEnum>(string? value, string name) where TEnum : struct, Enum =>
        string.IsNullOrWhiteSpace(value) ? null : AgentCaller.ParseEnum<TEnum>(value, name).ToString();

    private static HashSet<DayOfWeek> ReadDays(string[]? days) => [.. (days ?? []).Select(x => AgentCaller.ParseEnum<DayOfWeek>(x, "days"))];

    private static string[]? DayNames(IEnumerable<DayOfWeek> days) =>
        days.OrderBy(x => ((int)x + 6) % 7).Select(x => x.ToString()).ToArray() is { Length: > 0 } names ? names : null;

    private static AutomationTriggerInfo DescribeTrigger(AutomationRule x)
    {
        string type = x.TriggerType.ToString();

        return x.TriggerType switch
        {
            AutomationTriggerType.GameStatusTransition => new(type, GameStatus: x.TriggerEvent.ToString()),
            AutomationTriggerType.GameEnded => new(type, Team: x.TriggerTeam?.ToString()),
            AutomationTriggerType.TimeRemainingBelow => new(type, SecondsLeft: x.TriggerThreshold),
            AutomationTriggerType.ScoreThreshold => new(type, Score: x.TriggerThreshold, ScoreScope: x.TriggerScoreScope?.ToString(), Team: x.TriggerTeam?.ToString()),
            AutomationTriggerType.ClientIdle => new(type, IdleMinutes: x.IdleThresholdMinutes),
            AutomationTriggerType.Scheduled => new(type, Time: x.ScheduledTimeOfDay?.ToString("HH:mm"),
                Days: AutomationScheduleDays.TryParse(x.ScheduledDaysOfWeek, out List<DayOfWeek> days) ? DayNames(days) : null),
            AutomationTriggerType.PartyMilestone => new(type, PartyLocationId: x.PartyLocationId, PartyMilestone: x.PartyMilestone?.ToString(), MinutesBefore: x.PartyLeadMinutes, PartyRoom: x.PartyRoom),
            _ => new(type)
        };
    }

    internal static AutomationConditionInfo Describe(ConditionRow x)
    {
        string type = x.ConditionType.ToString();
        int? location = int.TryParse(x.LocationIdString, out int id) ? id : null;

        return x.ConditionType switch
        {
            AutomationConditionType.TimeWindow => new(type, From: x.Start.ToString("HH:mm"), To: x.End.ToString("HH:mm")),
            AutomationConditionType.DaysOfWeek => new(type, Days: DayNames(x.Days)),
            AutomationConditionType.ClientGameStatus => new(type, KioskId: Guid.TryParse(x.ClientIdString, out Guid kiosk) ? kiosk : null, Is: x.InGame),
            AutomationConditionType.DuringOpeningHours => new(type, LocationId: location, Is: x.Open),
            AutomationConditionType.PartyInProgress => new(type, LocationId: location, Room: x.Room, Is: x.PartyInProgress),
            _ => new(type)
        };
    }

    private static AutomationActionInfo Describe(AutomationActionRow x, string? words)
    {
        Guid kiosk = Guid.TryParse(x.TargetClientIdString, out Guid id) ? id : Guid.Empty;
        Guid? show = Guid.TryParse(x.ProjectionProgramIdString, out Guid showId) ? showId : null;
        int? screen = int.TryParse(x.DisplayIndexString, out int index) ? index : null;

        return x.ActionType switch
        {
            AutomationActionTypes.MusicControl => new(x.ActionType, kiosk, x.Operation, x.PlaylistId, x.ResumeIfLoaded,
                string.IsNullOrEmpty(x.Shuffle) ? null : x.Shuffle, string.IsNullOrEmpty(x.Repeat) ? null : x.Repeat, Description: words),
            AutomationActionTypes.StartProjectionProgram => new(x.ActionType, kiosk, ShowId: show, ShowRepeat: x.ShowRepeat, ShowPriority: x.ShowPriority, Screen: screen, Description: words),
            AutomationActionTypes.ProjectionProgramControl => new(x.ActionType, kiosk, x.ProjectionControlOperation, ShowId: show, Screen: screen, Description: words),
            AutomationActionTypes.DmxSceneControl => new(x.ActionType, kiosk, x.DmxOperation, SceneId: Guid.TryParse(x.SceneIdString, out Guid scene) ? scene : null, HoldSeconds: x.HoldSeconds, Description: words),
            AutomationActionTypes.PlayAudioClip => new(x.ActionType, kiosk, AudioClipId: Guid.TryParse(x.AudioClipIdString, out Guid clip) ? clip : null, Description: words),
            _ => new(x.ActionType, kiosk, Screen: screen, Description: words)
        };
    }
}
