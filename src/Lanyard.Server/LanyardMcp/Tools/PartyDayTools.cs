using System.ComponentModel;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyDayStepInfo(string Step, string BookedFor, string Due, string? DoneAt, int MinutesLate);

public record PartyDayInfo(
    Guid PartyId, string Title, string? PartyType, bool Provisional, int Guests, int? Adults, string? Room, string? HostName, string? Menu,
    [property: Description("Whether any are recorded. Agents can't read what they are: the person has to look in Lanyard.")] bool AllergiesGiven, string? Notes, string? PhoneWhileLateToArrive, int MovedLaterMinutes, string? NextStep, List<PartyDayStepInfo> Steps, string? RoomWarning);

public record PartyDayList(int LocationId, string Date, string Now, List<PartyDayInfo> Parties, string? NextParty);

// The Party day page, which every member of staff at the location has. The service checks the
// location and leaves out prices.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyDayTools(IPartyDayService partyDay, AgentCaller caller, TimeProvider timeProvider)
{
    private DateTime NowUtc => timeProvider.GetUtcNow().UtcDateTime;

    [McpServerTool(Name = "lanyard_party_day_get", Title = "Today's parties as they happen", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Today's parties at a location: what has happened at each, what's next, and what's late (5 minutes or more after it was due). "
        + "The contact's phone number is only given while a party is late to arrive.")]
    public async Task<PartyDayList> GetAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        PartyDayBoard board = await BoardAsync(await caller.ResolveLocationAsync(locationId));

        return new PartyDayList(board.LocationId, AgentText.Date(board.Day), AgentText.DateAndTime(NowUtc),
            [.. board.Parties.Select(x => Describe(x, board))], AgentText.DateAndTime(board.NextPartyUtc));
    }

    [McpServerTool(Name = "lanyard_party_day_mark", Title = "Mark what happened at a party", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Marks the next step of one of today's parties as done now, in your name. Only mark what the person says has happened. Steps go in order.")]
    public async Task<PartyDayInfo> MarkAsync(
        [Description("partyId from today's parties.")] Guid partyId,
        [Description("Arrival, LaserTag, Food, Finish or ClearRoom")] string step) =>
        Describe(AgentCaller.Unwrap(await partyDay.MarkAsync(await caller.GetScopeAsync(), partyId, AgentCaller.ParseEnum<PartyDayStepKind>(step, nameof(step)), await caller.GetUserIdAsync())));

    [McpServerTool(Name = "lanyard_party_day_undo", Title = "Undo a party mark", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes back the last step marked at one of today's parties, whoever marked it.")]
    public async Task<PartyDayInfo> UndoAsync(
        [Description("partyId from today's parties.")] Guid partyId,
        [Description("The last step marked: Arrival, LaserTag, Food, Finish or ClearRoom")] string step) =>
        Describe(AgentCaller.Unwrap(await partyDay.UndoAsync(await caller.GetScopeAsync(), partyId, AgentCaller.ParseEnum<PartyDayStepKind>(step, nameof(step)), await caller.GetUserIdAsync())));

    [McpServerTool(Name = "lanyard_party_day_move", Title = "Move a party later today", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets how many minutes late one of today's parties is running, which moves what's still to come at it. "
        + "The booking keeps its times and nobody is told. roomWarning says if another party needs the room first.")]
    public async Task<PartyDayInfo> MoveAsync(
        [Description("partyId from today's parties.")] Guid partyId,
        [Description("The whole delay from the booked times, not an addition to it. 0 puts it back to the booked times.")] int minutesLate)
    {
        PartyDayParty party = AgentCaller.Unwrap(await partyDay.SetDelayAsync(await caller.GetScopeAsync(), partyId, minutesLate, await caller.GetUserIdAsync()));

        return Describe(party, await BoardAsync(party.LocationId));
    }

    private async Task<PartyDayBoard> BoardAsync(int location) => AgentCaller.Unwrap(await partyDay.GetTodayAsync(await caller.GetScopeAsync(), location));

    private PartyDayInfo Describe(PartyDayParty party, PartyDayBoard? board = null)
    {
        DateTime now = NowUtc;
        PartyDayParty? clash = board is null ? null : PartyDayRules.RoomClash(board, party, party.DelayMinutes, now);

        return new PartyDayInfo(party.Id, party.Title, party.PartyType, party.IsProvisional, party.Guests, party.Adults, party.Room ?? (party.TakesWholeVenue ? party.Place : null), party.HostName, party.MenuType?.ToString(),
            party.AllergyNotes is not null, party.Notes, party.Phone, party.DelayMinutes, party.Next?.Kind.ToString(),
            [.. party.Steps.Select(x => new PartyDayStepInfo(x.Kind.ToString(), AgentText.DateAndTime(x.PlannedUtc), AgentText.DateAndTime(x.DueUtc), AgentText.DateAndTime(x.DoneUtc),
                x.IsLate(now) ? x.MinutesLate(now) : 0))],
            clash is null ? null : $"{clash.Title} needs its room ({clash.Place}) at {AgentText.DateAndTime(clash.NeedsRoomUtc)}, before this party is out of it.");
    }
}
