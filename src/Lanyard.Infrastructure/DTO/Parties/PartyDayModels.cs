using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.Parties;

// One thing that happens at a party. DueUtc is the booked time moved by however late the party is
// running; PlannedUtc is the booked time itself.
public record PartyDayStepView(PartyDayStepKind Kind, DateTime PlannedUtc, DateTime DueUtc, DateTime? DoneUtc)
{
    // A few minutes over is normal and would make the board cry wolf.
    public const int LateAfterMinutes = 5;

    public int MinutesLate(DateTime nowUtc) => DoneUtc is null ? (int)Math.Floor((nowUtc - DueUtc).TotalMinutes) : 0;

    public bool IsLate(DateTime nowUtc) => MinutesLate(nowUtc) >= LateAfterMinutes;
}

// A party as Party day shows it. It goes to every member of staff at the location, so it has no
// prices or payments, and Phone is only filled in while the party is late to arrive.
public record PartyDayParty
{
    public required Guid Id { get; init; }
    public required int LocationId { get; init; }

    // "Ava, turning 7" / "Private hire · Northgate Scouts", and "Ava, 7" where there's less room.
    public required string Title { get; init; }
    public required string ShortTitle { get; init; }
    public string? PartyType { get; init; }

    // Null for a private hire.
    public string? ChildName { get; init; }
    public int? ChildAge { get; init; }

    public bool IsPrivateHire { get; init; }
    public bool IsProvisional { get; init; }

    public int Guests { get; init; }
    public int? Adults { get; init; }
    public string? Room { get; init; }
    public bool TakesWholeVenue { get; init; }

    // Where it is: "Party room 2", "Whole venue" or "No room".
    public string Place => Room ?? (TakesWholeVenue ? "Whole venue" : "No room");
    public string? HostUserId { get; init; }
    public string? HostName { get; init; }
    public PartyMenuType? MenuType { get; init; }
    public string? AllergyNotes { get; init; }

    // All a screen on a wall is ever told: never what they are.
    public bool HasAllergies { get; init; }
    public string? Notes { get; init; }
    public string? Phone { get; init; }

    public required DateTime StartUtc { get; init; }
    public required DateTime EndUtc { get; init; }

    // The part of its booked time it has its room for: the location's room rules can say it only needs it for some.
    public required DateTime RoomFromUtc { get; init; }
    public required DateTime RoomUntilUtc { get; init; }
    public int DelayMinutes { get; init; }

    public DateTime NeedsRoomUtc => RoomFromUtc.AddMinutes(DelayMinutes);

    public DateTime LeavesRoomUtc => RoomUntilUtc.AddMinutes(DelayMinutes);

    // It only has its room for the first part of the party, and that part is over.
    public bool IsDoneWithRoom(DateTime nowUtc) => RoomUntilUtc < EndUtc && nowUtc >= LeavesRoomUtc;

    // Still to come, or here but playing laser tag first, say.
    public bool IsWaitingForRoom(DateTime nowUtc) => !HasArrived || (!HasLeft && RoomFromUtc > StartUtc && nowUtc < NeedsRoomUtc);

    public required IReadOnlyList<PartyDayStepView> Steps { get; init; }

    // Null once everything has been marked.
    public PartyDayStepView? Next => Steps.FirstOrDefault(x => x.DoneUtc is null);

    public PartyDayStepView? LastDone => Steps.LastOrDefault(x => x.DoneUtc is not null);

    public PartyDayStepView? Step(PartyDayStepKind kind) => Steps.FirstOrDefault(x => x.Kind == kind);

    public bool HasArrived => Step(PartyDayStepKind.Arrival)?.DoneUtc is not null;

    public bool HasLeft => Step(PartyDayStepKind.Finish)?.DoneUtc is not null;
}

public record PartyDayBoard(int LocationId, DateOnly Day, IReadOnlyList<string> Rooms, IReadOnlyList<PartyDayParty> Parties, DateTime? NextPartyUtc);

// Party day for a screen on a wall, where nobody has signed in: the board with everything a passer-by
// shouldn't read already taken out.
public record PartyDayScreen(string LocationName, PartyDayBoard Board);

// Current is in the room (or left without it being cleared); Next is the first party still to need it.
public record PartyDayRoom(string Name, PartyDayParty? Current, PartyDayParty? Next, bool IsTight);

// The kiosk a Party day widget is showing on. ViewerToken is its proof that it really is that kiosk,
// not somebody who opened the address. StaffMaySee is false on a screen staff sign in on while nobody
// just checked is signed in, which leaves names and allergies out whatever the widget says.
public record PartyDayKiosk(Guid WidgetId, Guid ClientId, string? ViewerToken, bool StaffMaySee);
