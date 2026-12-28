using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.Parties;

public sealed record PartyRequestView(string Text, DateTime? ReadUtc);

// What a customer typed when they booked on Just Step Online. Only the party's own page may show the text:
// it can mention a child's allergies or health. Same access as the party, a manager at its location.
public interface IPartyRequestService
{
    // Ok(null) when the party has none.
    Task<Result<PartyRequestView?>> GetAsync(LocationScope scope, Guid bookingId);

    // textRead is the text that was on screen: if an import has changed it since, this fails.
    Task<Result<bool>> MarkReadAsync(LocationScope scope, Guid bookingId, string textRead, string actingUserId);
}
