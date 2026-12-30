using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.Parties;

/// <summary>
/// A location's automatic party rooms. Rules are in order, highest priority first, and the last is always
/// the one for all other parties. Rooms has the removed ones that a rule still names too. Types are what the
/// coming parties are, for counting what a rule matches. NeedRoom are the coming parties without a room.
/// </summary>
public record AutoRooms(bool IsOn, int ClearMinutes, List<AutoRoomRule> Rules, bool CoversBooked, DateTime? UpdateDate,
    List<AutoRoomOption> Rooms, List<UpcomingPartyType> Types, List<PartyNeedingRoom> NeedRoom);

/// <summary>One rule. Id is empty until it's saved. ForMinutes null is until they leave.</summary>
public record AutoRoomRule(Guid Id, string? Words, bool AnyPrivateHire, bool AllOthers, bool WholeVenue, List<Guid> RoomIds, int FromMinutes = 0, int? ForMinutes = null);

/// <summary>MaxChildren null is no limit.</summary>
public record AutoRoomOption(Guid Id, string Name, bool Removed = false, int? MaxChildren = null);

public record UpcomingPartyType(string PartyType, PrivateHireKind? HireKind, int Parties);

/// <summary>
/// TooBigFor are the rooms its rule would give it that are too small for its children, and NoRoomIsBigEnough is
/// true when every room at the location is. CountsGuests is true for a private hire, where Children is guests of any age.
/// </summary>
public record PartyNeedingRoom(Guid Id, string Name, DateTime StartUtc, int Children, List<string> TooBigFor, bool NoRoomIsBigEnough = false, bool CountsGuests = false);

/// <summary>What to save. IncludeBooked sets the rooms of the parties already booked too.</summary>
public record AutoRoomsInput(bool IsOn, int ClearMinutes, List<AutoRoomRule> Rules, bool IncludeBooked = false);

/// <summary>What saving for the parties already booked too would do: how many have each room now and after,
/// the parties whose room would change, and the ones that would still have none.</summary>
public record AutoRoomsPreview(List<AutoRoomCount> Rooms, List<AutoRoomChange> Changes);

/// <summary>Room is a room's name, "Whole venue" or "No room".</summary>
public record AutoRoomCount(string Room, int Now, int After);

/// <summary>From and To are a room's name or "Whole venue", and null for no room. CountsGuests is true for a private hire.</summary>
public record AutoRoomChange(Guid Id, string Name, DateTime StartUtc, string? From, string? To, int Children, bool CountsGuests = false);
