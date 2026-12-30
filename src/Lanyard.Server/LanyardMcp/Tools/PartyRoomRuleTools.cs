using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyRoomRuleEntry(
    [property: Description("What the rule gives its parties: true for the whole venue, with no room of their own. Then rooms is empty.")] bool WholeVenue,
    [property: Description("Room ids, first choice first.")] List<Guid> RoomIds,
    [property: Description("Words separated by commas. The rule matches a party whose type, or kind of private hire, has one of them. Leave out on the last rule.")] string? Words = null,
    [property: Description("The rule matches every private hire as well.")] bool AnyPrivateHire = false,
    [property: Description("Minutes after arrival that they get the room. 0 for the whole party.")] int FromMinutes = 0,
    [property: Description("How many minutes they have it. Leave out for until they leave.")] int? ForMinutes = null,
    [property: Description("The rule's id if it's already saved. Leave out for a new one.")] Guid? RuleId = null);

public record PartyNeedingRoomInfo(
    Guid PartyId, string Name, string Date, string StartTime, int Children,
    [property: Description("Rooms its rule would give it that don't hold that many children. Any others were taken.")] List<string> TooBigFor);

public record PartyRoomOptionInfo(Guid Id, string Name, [property: Description("No longer a room, but a rule still names it.")] bool Removed,
    [property: Description("The most children it's given automatically. Null is no limit.")] int? HoldsUpTo);

public record PartyTypeCount(string? PartyType, string? PrivateHireKind, int Parties);

public record PartyRoomRules(
    int LocationId, bool On,
    [property: Description("Highest priority first. The last rule is for all other parties.")] List<PartyRoomRuleEntry> Rules,
    [property: Description("How long a room needs between two parties.")] int MinutesToClearRoom,
    [property: Description("False when the rules were last saved for new bookings only.")] bool CoversPartiesAlreadyBooked,
    List<PartyRoomOptionInfo> Rooms,
    [property: Description("What the upcoming parties are, to choose words from.")] List<PartyTypeCount> UpcomingTypes,
    [property: Description("Upcoming parties without a room.")] List<PartyNeedingRoomInfo> NeedRoom);

public record PartyRoomCountInfo(string Room, int Now, int After);

public record PartyRoomChangeInfo(Guid PartyId, string Name, string Date, string StartTime, int Children, string From, string To)
{
    public static PartyRoomChangeInfo Describe(AutoRoomChange x) => new(x.Id, x.Name, RotaTime.LocalDate(x.StartUtc).ToString("yyyy-MM-dd"), RotaTime.LocalTime(x.StartUtc).ToString("HH:mm"),
        x.Children, x.From ?? PartyAutoRoomService.NoRoom, x.To ?? PartyAutoRoomService.NoRoom);
}

public record PartyRoomRulesPreview(
    [property: Description("How many upcoming parties have each room now, and would after.")] List<PartyRoomCountInfo> Rooms,
    [property: Description("Parties whose room would change, or that would still have none.")] List<PartyRoomChangeInfo> Changes);

// The Party rooms section of the Booking import page.
[McpServerToolType]
[Authorize(Roles = "Admin")]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyRoomRuleTools(IPartyAutoRoomService autoRooms, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_party_room_rules_get", Title = "Party room rules", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The rules that put a location's parties in rooms automatically, whether they're on, and which upcoming parties need a room.")]
    public async Task<PartyRoomRules> GetAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);

        return Describe(location, AgentCaller.Unwrap(await autoRooms.GetAsync(await caller.GetScopeAsync(), location)));
    }

    [McpServerTool(Name = "lanyard_party_room_rules_preview", Title = "Preview party room rules", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What a set of room rules would do to the parties already booked. Changes nothing.")]
    public async Task<PartyRoomRulesPreview> PreviewAsync(
        [Description("Every rule, highest priority first, ending with the one for all other parties.")] List<PartyRoomRuleEntry> rules,
        [Description("Leave out for the saved time.")] int? minutesToClearRoom = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        AutoRoomsPreview preview = AgentCaller.Unwrap(await autoRooms.PreviewAsync(scope, location, await InputAsync(scope, location, true, rules, minutesToClearRoom, true)));

        return new PartyRoomRulesPreview(
            [.. preview.Rooms.Select(x => new PartyRoomCountInfo(x.Room, x.Now, x.After))],
            [.. preview.Changes.Select(PartyRoomChangeInfo.Describe)]);
    }

    [McpServerTool(Name = "lanyard_party_room_rules_set", Title = "Set party room rules", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Saves a location's room rules and switches them on or off. The rules you pass replace the saved ones, so start from lanyard_party_room_rules_get. Rooms a person chose don't change, unless a rule gives the party the whole venue. "
        + "Before including parties already booked, show the person lanyard_party_room_rules_preview. Switching off keeps the rules and leaves parties in the rooms they have.")]
    public async Task<PartyRoomRules> SetAsync(
        bool on,
        [Description("Every rule, highest priority first, ending with the one for all other parties. Leave out to keep the saved ones.")] List<PartyRoomRuleEntry>? rules = null,
        [Description("How long a room needs between two parties. Leave out to keep the saved time.")] int? minutesToClearRoom = null,
        [Description("Also set the rooms of parties already booked. Otherwise the rules are for new bookings only.")] bool includePartiesAlreadyBooked = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        if (!on && (rules is not null || minutesToClearRoom is not null))
        {
            throw new ModelContextProtocol.McpException("Rules and the time to clear a room can only be saved with the rules switched on. To switch them off, leave both out.");
        }

        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        AutoRoomsInput input = await InputAsync(scope, location, on, rules, minutesToClearRoom, includePartiesAlreadyBooked);

        return Describe(location, AgentCaller.Unwrap(await autoRooms.SaveAsync(scope, location, input, await caller.GetUserIdAsync())));
    }

    private async Task<AutoRoomsInput> InputAsync(LocationScope scope, int location, bool on, List<PartyRoomRuleEntry>? rules, int? clearMinutes, bool includeBooked)
    {
        AutoRooms saved = AgentCaller.Unwrap(await autoRooms.GetAsync(scope, location));
        List<AutoRoomRule> wanted = rules is null ? saved.Rules :
        [
            .. rules.Select((x, i) => new AutoRoomRule(x.RuleId ?? Guid.Empty, x.Words, x.AnyPrivateHire, i == rules.Count - 1, x.WholeVenue, x.RoomIds, x.FromMinutes, x.ForMinutes))
        ];

        if (rules is { Count: > 0 } && (!string.IsNullOrWhiteSpace(rules[^1].Words) || rules[^1].AnyPrivateHire))
        {
            throw new ModelContextProtocol.McpException("The last rule is for all other parties, so it can't have words or be for private hires. Add one after it.");
        }

        return new AutoRoomsInput(on, clearMinutes ?? saved.ClearMinutes, wanted, includeBooked);
    }

    private static PartyRoomRules Describe(int location, AutoRooms x) => new(
        location, x.IsOn,
        [.. x.Rules.Select(r => new PartyRoomRuleEntry(r.WholeVenue, r.RoomIds, r.Words, r.AnyPrivateHire, r.FromMinutes, r.ForMinutes, r.Id == Guid.Empty ? null : r.Id))],
        x.ClearMinutes, x.CoversBooked,
        [.. x.Rooms.Select(r => new PartyRoomOptionInfo(r.Id, r.Name, r.Removed, r.MaxChildren))],
        [.. x.Types.Select(t => new PartyTypeCount(string.IsNullOrWhiteSpace(t.PartyType) ? null : t.PartyType, t.HireKind?.ToString(), t.Parties))],
        [.. x.NeedRoom.Select(p => new PartyNeedingRoomInfo(p.Id, p.Name, Date(p.StartUtc), Time(p.StartUtc), p.Children, p.TooBigFor))]);

    private static string Date(DateTime utc) => RotaTime.LocalDate(utc).ToString("yyyy-MM-dd");

    private static string Time(DateTime utc) => RotaTime.LocalTime(utc).ToString("HH:mm");
}
