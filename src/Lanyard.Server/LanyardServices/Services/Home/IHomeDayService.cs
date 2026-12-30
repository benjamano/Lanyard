using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Home;

namespace Lanyard.Application.Services.Home;

public interface IHomeDayService
{
    // Today at one location, for the day board. Admins, and the location's own managers. Shared
    // between everyone looking at the same location for a short while; fresh skips that and reads
    // the day again (something has just changed).
    Task<Result<HomeDay>> GetDayAsync(LocationScope scope, string userId, int locationId, bool fresh = false);

    // The locations an Admin can switch between, with how each is doing. Admins only. The counts are
    // left at zero when there is only one location, because nothing shows them.
    Task<Result<List<HomeLocation>>> GetLocationsAsync(LocationScope scope);

    // Everyone else whose published shift at the same location overlaps the person's own. The shift
    // has to be theirs. Names and times only: any member of staff can see this.
    Task<Result<List<HomeColleague>>> GetColleaguesAsync(string userId, Guid shiftId);
}
