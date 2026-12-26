using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.LaserArena;

public interface IArenaScreenService
{
    /// <summary>
    /// What the Arena screen shows between games: the kiosk's Hall of Fame, the venue's name, colour
    /// and opening hours, and the parties still to come. Everything is read for
    /// <paramref name="companyId"/> only, because a kiosk's dashboard runs with nobody signed in.
    /// <paramref name="baseUrl"/> is Lanyard's own address, for the code that opens the latest game on a phone.
    /// A part that can't be read is left out rather than failing the screen.
    /// </summary>
    Task<Result<ArenaIdleData>> GetIdleDataAsync(int companyId, Guid clientId, HallOfFamePeriod period, bool showParties, string baseUrl, DateTime nowUtc);
}
