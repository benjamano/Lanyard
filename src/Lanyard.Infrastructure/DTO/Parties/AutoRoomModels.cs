namespace Lanyard.Infrastructure.DTO.Parties;

/// <summary>
/// A location's automatic party rooms. LaserRoomName is there even when the room has been removed, which
/// stops them until another is chosen. CoversBooked is false when it's only for parties booked since it
/// was switched on. NeedRoom are the coming parties it has found no room for.
/// </summary>
public record AutoRooms(bool IsOn, string LaserWords, Guid? LaserRoomId, string? LaserRoomName, bool LaserRoomRemoved, bool CoversBooked, List<PartyNeedingRoom> NeedRoom);

public record PartyNeedingRoom(Guid Id, string Name, DateTime StartUtc);

/// <summary>What to save. IncludeBooked only matters when switching on: whether to place the parties already booked too.</summary>
public record AutoRoomsInput(bool IsOn, string? LaserWords, Guid? LaserRoomId, bool IncludeBooked = false);

/// <summary>Where the coming parties would go, by room in the diary's order, and the ones that wouldn't fit.</summary>
public record AutoRoomsPreview(List<AutoRoomCount> Rooms, List<PartyNeedingRoom> NoRoom);

public record AutoRoomCount(string Room, int Parties);
