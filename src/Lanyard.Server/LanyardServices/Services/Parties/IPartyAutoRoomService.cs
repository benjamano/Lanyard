using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;

namespace Lanyard.Application.Services.Parties;

// A location's automatic party rooms: whether they're on, and the rules. Admins only, except that anyone
// who can see its parties can ask how they use their rooms. IPartyRoomAssigner sets the rooms themselves.
public interface IPartyAutoRoomService
{
    Task<Result<AutoRooms>> GetAsync(LocationScope scope, int locationId);

    // What saving these for the parties already booked would do. Changes nothing.
    Task<Result<AutoRoomsPreview>> PreviewAsync(LocationScope scope, int locationId, AutoRoomsInput input);

    // Switching off leaves every party in the room it has.
    Task<Result<AutoRooms>> SaveAsync(LocationScope scope, int locationId, AutoRoomsInput input, string actingUserId);

    // The rules as they are now, for showing when each party has its room. Null while they're off.
    Task<Result<PartyRoomSetup?>> GetSetupAsync(int locationId);
}
