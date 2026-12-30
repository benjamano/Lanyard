using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

// A room typed on bookings that isn't in the location's list, and how many bookings use it.
public record UnlistedPartyRoom(string Name, int Bookings);

// The rooms parties are held in at a location: the diary's columns and the booking form's buttons.
// Same access rule as bookings: Admin, or a Manager at that location.
public interface IPartyRoomService
{
    // Active rooms in the order they are shown.
    Task<Result<List<PartyRoom>>> GetRoomsAsync(LocationScope scope, int locationId);

    Task<Result<PartyRoom>> GetRoomAsync(LocationScope scope, Guid roomId);

    // Rooms on this location's bookings (not cancelled) that aren't in the list, most-used first.
    Task<Result<List<UnlistedPartyRoom>>> GetUnlistedRoomsAsync(LocationScope scope, int locationId);

    Task<Result<PartyRoom>> AddRoomAsync(LocationScope scope, int locationId, string name, string actingUserId, int? maxChildren = null);

    // Everything that names the room goes with a new name: the location's bookings, its kiosks and the
    // automations for its parties. Where rooms are set automatically, a new size sets the rooms of
    // the parties already booked again, as PreviewSizeAsync says. Null is no limit.
    Task<Result<PartyRoom>> UpdateRoomAsync(LocationScope scope, Guid roomId, string name, int? maxChildren, string actingUserId);

    // The coming parties that would change room if this one held this many children. Changes nothing.
    Task<Result<List<AutoRoomChange>>> PreviewSizeAsync(LocationScope scope, Guid roomId, int? maxChildren);

    // Soft delete. Bookings keep the room's name.
    Task<Result<bool>> RemoveRoomAsync(LocationScope scope, Guid roomId, string actingUserId);

    // Swaps the room with its neighbour; direction -1 = up, 1 = down.
    Task<Result<bool>> MoveRoomAsync(LocationScope scope, Guid roomId, int direction, string actingUserId);
}
