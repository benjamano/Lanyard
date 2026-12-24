using Lanyard.App.Components.Conditions;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Kiosk;

namespace Lanyard.App.Components.Automation;

// The one-line summaries on the rule page: what each condition checks and what each action does.
public static class AutomationRuleText
{
    public static string Condition(ConditionRow row, AutomationRuleOptions options) => row.ConditionType switch
    {
        AutomationConditionType.TimeWindow => $"Time is between {row.Start:HH:mm} and {row.End:HH:mm}",
        AutomationConditionType.DaysOfWeek => row.Days.Count == 0
            ? "Day of week (none chosen)"
            : "Day is " + string.Join(", ", DayChips.WeekOrder.Where(row.Days.Contains).Select(d => d.ToString()[..3])),
        AutomationConditionType.ClientGameStatus => string.IsNullOrEmpty(row.ClientIdString)
            ? "Kiosk in a game (no kiosk chosen)"
            : $"{options.Client(row.ClientIdString)?.Name ?? "A deleted kiosk"} {(row.InGame ? "is" : "isn't")} in a game",
        AutomationConditionType.PartyInProgress => Location(row, options) is string venue
            ? $"{(row.PartyInProgress ? "A party is on" : "No party is on")} at {venue}{(string.IsNullOrWhiteSpace(row.Room) ? "" : $", {row.Room.Trim()}")}"
            : "Party on (no location chosen)",
        AutomationConditionType.DuringOpeningHours => Location(row, options) is string place
            ? $"{place} is {(row.Open ? "open" : "closed")}"
            : "Location open (none chosen)",
        // Loud on purpose, like ConditionRows.ToConditions: a new type needs its own words.
        _ => throw new InvalidOperationException($"AutomationRuleText.Condition has no words for {row.ConditionType}.")
    };

    public static string ConditionIcon(AutomationConditionType type) => type switch
    {
        AutomationConditionType.TimeWindow => "clock",
        AutomationConditionType.DaysOfWeek => "calendar-days",
        AutomationConditionType.PartyInProgress => "party-popper",
        AutomationConditionType.DuringOpeningHours => "map-pin",
        _ => "monitor"
    };

    public static string Action(AutomationActionRow row, AutomationRuleOptions options) =>
        Summary(row, options)?.What ?? "An action whose settings couldn't be read";

    // The kiosk it runs on, then the screen and any optional settings.
    public static string ActionDetail(AutomationActionRow row, AutomationRuleOptions options)
    {
        string kiosk = string.IsNullOrEmpty(row.TargetClientIdString)
            ? "No kiosk chosen"
            : options.Client(row.TargetClientIdString)?.Name ?? "A deleted kiosk";

        string screen = row.UsesScreens && int.TryParse(row.DisplayIndexString, out int index)
            ? $", {DisplayIdentifyRules.ScreenTitle(index).ToLowerInvariant()}"
            : "";

        return kiosk + screen + Summary(row, options)?.Extras;
    }

    public static string ActionIcon(string actionType) => actionType switch
    {
        AutomationActionTypes.DmxSceneControl => "lightbulb",
        AutomationActionTypes.PlayAudioClip => "megaphone",
        AutomationActionTypes.MusicControl => "eighth-notes",
        _ => "tv-minimal"
    };

    private static AutomationActionSummary? Summary(AutomationActionRow row, AutomationRuleOptions options) =>
        AutomationActionDescriptions.Summarise(row.ActionType, row.ToParametersJson(), (kind, id) => kind switch
        {
            AutomationActionTargetKind.Playlist => options.Playlists.FirstOrDefault(x => x.Id == id)?.Name,
            AutomationActionTargetKind.ProjectionProgram => options.Programs.FirstOrDefault(x => x.Id == id)?.Name,
            AutomationActionTargetKind.DmxScene => row.Scenes.FirstOrDefault(x => x.Id == id)?.Name,
            AutomationActionTargetKind.AudioClip => options.AudioClips.FirstOrDefault(x => x.Id == id)?.Name,
            _ => null
        });

    private static string? Location(ConditionRow row, AutomationRuleOptions options) =>
        int.TryParse(row.LocationIdString, out int id) ? options.LocationName(id) ?? "a deleted location" : null;
}
