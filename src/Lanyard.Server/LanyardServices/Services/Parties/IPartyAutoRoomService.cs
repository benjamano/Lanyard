using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;

namespace Lanyard.Application.Services.Parties;

// A location's automatic party rooms setting. Same access rule as bookings: Admin, or a Manager at that
// location. The rooms themselves are set by IPartyRoomAssigner.
public interface IPartyAutoRoomService
{
    Task<Result<AutoRooms>> GetAsync(LocationScope scope, int locationId);

    // What switching on for the parties already booked would do. Changes nothing.
    Task<Result<AutoRoomsPreview>> PreviewAsync(LocationScope scope, int locationId, string? laserWords, Guid? laserRoomId);

    // Switching off leaves every party in the room it has.
    Task<Result<AutoRooms>> SaveAsync(LocationScope scope, int locationId, AutoRoomsInput input, string actingUserId);
}
