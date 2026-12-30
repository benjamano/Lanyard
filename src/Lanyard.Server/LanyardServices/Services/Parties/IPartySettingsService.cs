using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Parties;

// A location's party timings and menu. Same access rule as bookings: Admin, or a Manager at
// that location.
public interface IPartySettingsService
{
    // The saved settings, or the defaults (unsaved, Id empty) when the location has none yet.
    Task<Result<PartyLocationSettings>> GetSettingsAsync(LocationScope scope, int locationId);

    Task<Result<PartyLocationSettings>> SaveSettingsAsync(LocationScope scope, PartyLocationSettings settings, string actingUserId);

    // What the parent page and invitation say about the venue, and when a parent's changes close.
    // Leaves the timings alone.
    Task<Result<PartyPageSettings>> SavePageSettingsAsync(LocationScope scope, int locationId, PartyPageSettings page, string actingUserId);

    // Which parties play laser tag, how many games, and whether finished games are added to them
    // automatically. Leaves the timings alone.
    Task<Result<PartyLaserSettings>> SaveLaserSettingsAsync(LocationScope scope, int locationId, PartyLaserSettings laser, string actingUserId);

    // The types of party the location books, most used first, then the kinds of private hire.
    Task<Result<List<PartyLaserType>>> GetLaserPartyTypesAsync(LocationScope scope, int locationId);

    // Active items for the location, by kind then sort order.
    Task<Result<List<PartyMenuItem>>> GetMenuAsync(LocationScope scope, int locationId);

    // Creates the item when Id is empty (added at the end of its kind), otherwise updates its text.
    Task<Result<PartyMenuItem>> SaveMenuItemAsync(LocationScope scope, PartyMenuItem item, string actingUserId);

    // Soft delete: the item stops printing on new sheets.
    Task<Result<bool>> RemoveMenuItemAsync(LocationScope scope, Guid itemId, string actingUserId);

    // Whether venue screens may show the birthday child's first name. Company-wide; anyone in the
    // company can read it, only an Admin can change it.
    Task<Result<bool>> GetShowNamesOnScreensAsync(LocationScope scope, int companyId);

    Task<Result<bool>> SetShowNamesOnScreensAsync(LocationScope scope, int companyId, bool show, string actingUserId);

    // Whether typed announcements may say the birthday child's first name out loud. Separate from
    // screens; anyone in the company can read it, only an Admin can change it.
    Task<Result<bool>> GetSpeakNamesAloudAsync(LocationScope scope, int companyId);

    Task<Result<bool>> SetSpeakNamesAloudAsync(LocationScope scope, int companyId, bool speak, string actingUserId);

    // Swaps the item with its neighbour of the same kind; direction -1 = up, 1 = down.
    Task<Result<bool>> MoveMenuItemAsync(LocationScope scope, Guid itemId, int direction);
}
