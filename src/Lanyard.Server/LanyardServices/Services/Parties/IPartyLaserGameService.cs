using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;

namespace Lanyard.Application.Services.Parties;

// Which laser games a party played, for its certificate. Like Party day it's for everyone who works at
// the location: an Admin at any location of their company, anyone else only where they signed in.
public interface IPartyLaserGameService
{
    // Empty for a cancelled party, one with no games yet, and one that finished over 30 days ago.
    Task<Result<PartyLaserGames>> GetAsync(LocationScope scope, Guid bookingId);

    // Adding one that's already there is fine. A game that wasn't played here while the party was is refused.
    Task<Result<PartyLaserGames>> AddAsync(LocationScope scope, Guid bookingId, IReadOnlyCollection<Guid> gameIds, string actingUserId);

    // Removing says it wasn't the party's game, so it's never suggested or added for it again. Undoing an add doesn't.
    Task<Result<PartyLaserGames>> RemoveAsync(LocationScope scope, Guid bookingId, IReadOnlyCollection<Guid> gameIds, string actingUserId, bool undo = false);

    // What the certificates say. Refused while the scores can still change.
    Task<Result<PartyCertificates>> GetCertificatesAsync(LocationScope scope, Guid bookingId, PartyCertificateChoice choice);
}
