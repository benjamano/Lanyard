using System.Text.Json;
using Lanyard.App.Components.Conditions;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;

namespace Lanyard.App.Components.Automation;

// A rule while it's being edited: every trigger type's fields at once, plus its conditions and
// actions. Holds no services, so the rule page and the classic rule window share it and it can be
// tested by itself. The checks are the ones AutomationRuleService applies on save.
public sealed class AutomationRuleForm
{
    public const string AnyTeam = "any";

    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string TriggerClientIdString { get; set; } = string.Empty;
    public string TriggerTypeString { get; set; } = AutomationTriggerType.GameStatusTransition.ToString();
    public string TriggerEventString { get; set; } = GameStatus.InGame.ToString();

    public int? IdleThresholdMinutes { get; set; } = 30;
    public TimeOnly ScheduledTimeOfDay { get; set; } = new(9, 0);
    public HashSet<DayOfWeek> ScheduledDays { get; set; } = [];

    public int? TimeRemainingSeconds { get; set; } = 60;
    public int? ScoreThreshold { get; set; } = 1000;
    public string ScoreScopeString { get; set; } = AutomationScoreScope.AnyPlayer.ToString();
    public string ScoreTeamString { get; set; } = AnyTeam;
    public string WinningTeamString { get; set; } = AnyTeam;

    public string PartyLocationIdString { get; set; } = string.Empty;
    public string PartyMilestoneString { get; set; } = PartyMilestone.Start.ToString();
    public int? PartyLeadMinutes { get; set; } = 0;
    public string? PartyRoom { get; set; }

    public List<ConditionRow> Conditions { get; set; } = [];
    public List<AutomationActionRow> Actions { get; set; } = [];

    public AutomationTriggerType TriggerType => Enum.Parse<AutomationTriggerType>(TriggerTypeString);

    // Scheduled and party time rules don't watch the chosen kiosk: it's only a label.
    public bool IsClientOnlyALabel => TriggerType is AutomationTriggerType.Scheduled or AutomationTriggerType.PartyMilestone;

    public int? PartyLocationId => int.TryParse(PartyLocationIdString, out int id) ? id : null;

    public string? PartyTriggerError => PartyTriggerRules.Validate(PartyLocationId, Milestone, PartyLeadMinutes, PartyRoom);

    public string? ConditionsError => AutomationRuleService.ValidateConditions(ConditionRows.ToConditions(Conditions));

    public bool IsTriggerValid =>
        (TriggerType != AutomationTriggerType.PartyMilestone || PartyTriggerError is null)
        && AutomationRuleService.ValidateTrigger(
            TriggerType,
            IdleThresholdMinutes,
            ScheduledTimeOfDay,
            AutomationScheduleDays.Serialize(ScheduledDays),
            TriggerType == AutomationTriggerType.ScoreThreshold ? ScoreThreshold : TimeRemainingSeconds,
            Enum.Parse<AutomationScoreScope>(ScoreScopeString)) is null;

    public bool AreDetailsValid => !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrEmpty(TriggerClientIdString) && IsTriggerValid;

    public bool AreActionsValid => Actions.Count > 0 && Actions.All(x => x.IsValid);

    public bool IsValid => AreDetailsValid && ConditionsError is null && AreActionsValid;

    private PartyMilestone? Milestone => Enum.TryParse(PartyMilestoneString, out PartyMilestone milestone) ? milestone : null;

    // Everything but the actions. The classic window needs these before its first await (see
    // AutomationRuleEditorBase), and an action's screens and scenes are loaded one at a time after.
    public static AutomationRuleForm FromDetails(AutomationRule saved)
    {
        AutomationRuleForm form = new()
        {
            Name = saved.Name,
            IsEnabled = saved.IsEnabled,
            TriggerClientIdString = saved.TriggerClientId.ToString(),
            TriggerEventString = saved.TriggerEvent.ToString(),
            TriggerTypeString = saved.TriggerType.ToString(),
            IdleThresholdMinutes = saved.IdleThresholdMinutes ?? 30,
            ScheduledTimeOfDay = saved.ScheduledTimeOfDay ?? new TimeOnly(9, 0),
            ScoreScopeString = (saved.TriggerScoreScope ?? AutomationScoreScope.AnyPlayer).ToString(),
            ScoreTeamString = saved.TriggerTeam?.ToString() ?? AnyTeam,
            WinningTeamString = saved.TriggerTeam?.ToString() ?? AnyTeam,
            PartyLocationIdString = saved.PartyLocationId?.ToString() ?? string.Empty,
            PartyMilestoneString = (saved.PartyMilestone ?? PartyMilestone.Start).ToString(),
            PartyLeadMinutes = saved.PartyLeadMinutes ?? 0,
            PartyRoom = saved.PartyRoom,
            Conditions = ConditionRows.From(saved.Conditions)
        };

        if (saved.TriggerType == AutomationTriggerType.TimeRemainingBelow)
        {
            form.TimeRemainingSeconds = saved.TriggerThreshold ?? 60;
        }
        else if (saved.TriggerType == AutomationTriggerType.ScoreThreshold)
        {
            form.ScoreThreshold = saved.TriggerThreshold ?? 1000;
        }

        if (saved.TriggerType == AutomationTriggerType.Scheduled
            && !string.IsNullOrWhiteSpace(saved.ScheduledDaysOfWeek)
            && AutomationScheduleDays.TryParse(saved.ScheduledDaysOfWeek, out List<DayOfWeek> days))
        {
            form.ScheduledDays = [.. days];
        }

        return form;
    }

    // The rule to save. Only the chosen trigger type's fields are kept. Call once IsValid.
    public AutomationRule ToRule(Guid ruleId)
    {
        AutomationTriggerType type = TriggerType;
        bool isParty = type == AutomationTriggerType.PartyMilestone;

        return new AutomationRule
        {
            Id = ruleId,
            Name = Name,
            IsEnabled = IsEnabled,
            IsActive = true,
            TriggerClientId = Guid.TryParse(TriggerClientIdString, out Guid clientId) ? clientId : Guid.Empty,
            TriggerType = type,
            TriggerEvent = Enum.Parse<GameStatus>(TriggerEventString),
            IdleThresholdMinutes = type == AutomationTriggerType.ClientIdle ? IdleThresholdMinutes : null,
            ScheduledTimeOfDay = type == AutomationTriggerType.Scheduled ? ScheduledTimeOfDay : null,
            ScheduledDaysOfWeek = type == AutomationTriggerType.Scheduled ? AutomationScheduleDays.Serialize(ScheduledDays) : null,
            TriggerThreshold = type switch
            {
                AutomationTriggerType.TimeRemainingBelow => TimeRemainingSeconds,
                AutomationTriggerType.ScoreThreshold => ScoreThreshold,
                _ => null
            },
            TriggerScoreScope = type == AutomationTriggerType.ScoreThreshold ? Enum.Parse<AutomationScoreScope>(ScoreScopeString) : null,
            TriggerTeam = type switch
            {
                AutomationTriggerType.ScoreThreshold when Enum.TryParse(ScoreTeamString, out Team scoreTeam) => scoreTeam,
                AutomationTriggerType.GameEnded when Enum.TryParse(WinningTeamString, out Team winningTeam) => winningTeam,
                _ => null
            },
            PartyLocationId = isParty ? PartyLocationId : null,
            PartyMilestone = isParty ? Milestone : null,
            PartyLeadMinutes = isParty ? PartyLeadMinutes : null,
            PartyRoom = isParty && !string.IsNullOrWhiteSpace(PartyRoom) ? PartyRoom.Trim() : null,
            Conditions = ConditionRows.ToConditions(Conditions),
            Actions =
            [
                .. Actions.Select((row, i) => new AutomationRuleAction
                {
                    Id = row.ExistingActionId ?? Guid.NewGuid(),
                    AutomationRuleId = ruleId,
                    ActionType = row.ActionType,
                    ParametersJson = row.ToParametersJson(),
                    SortOrder = i,
                    IsActive = true
                })
            ]
        };
    }

    // What a save would store, as text, to tell whether anything has changed. Ids are left out: a new
    // condition or action gets a fresh one every time.
    public string Snapshot()
    {
        AutomationRule rule = ToRule(Guid.Empty);

        return JsonSerializer.Serialize(new
        {
            rule.Name,
            rule.IsEnabled,
            rule.TriggerClientId,
            rule.TriggerType,
            rule.TriggerEvent,
            rule.IdleThresholdMinutes,
            rule.ScheduledTimeOfDay,
            rule.ScheduledDaysOfWeek,
            rule.TriggerThreshold,
            rule.TriggerScoreScope,
            rule.TriggerTeam,
            rule.PartyLocationId,
            rule.PartyMilestone,
            rule.PartyLeadMinutes,
            rule.PartyRoom,
            Conditions = rule.Conditions.Select(x => new { x.ConditionType, x.ParametersJson }),
            Actions = rule.Actions.Select(x => new { x.ActionType, x.ParametersJson })
        });
    }
}
