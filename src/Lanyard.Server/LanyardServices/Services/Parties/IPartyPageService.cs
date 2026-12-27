using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;

namespace Lanyard.Application.Services.Parties;

/// <summary>
/// Staff's side of a party's parent page: sending the link, seeing the answers, turning it off. Same
/// access rule as bookings (Admin, or a Manager at that location).
/// </summary>
public interface IPartyPageService
{
    /// <summary>Whether party pages are switched on at a location.</summary>
    Task<bool> IsOnAsync(int locationId);

    /// <summary>The party's link. Ok(null) when it has none.</summary>
    Task<Result<PartyLinkView?>> GetLinkAsync(LocationScope scope, Guid bookingId);

    /// <summary>The party's link, made if it has none, and recorded as sent now. Doesn't send anything itself.</summary>
    Task<Result<PartyLinkView>> SendLinkAsync(LocationScope scope, Guid bookingId, string actingUserId);

    /// <summary>Stops the parent page and the invitation. The parent's answers stay on the booking.</summary>
    Task<Result<bool>> TurnOffAsync(LocationScope scope, Guid bookingId, string actingUserId);

    /// <summary>A location's page with a made-up party on it, for checking the settings.</summary>
    Task<Result<ParentPartyPage>> GetPreviewAsync(LocationScope scope, int locationId);
}

/// <summary>
/// What the two links open, for people who aren't signed in. The token is what lets them in, so every
/// answer is held to the one party it belongs to.
/// </summary>
public interface IPublicPartyPageService
{
    Task<Result<PartyPageView<ParentPartyPage>>> GetParentPageAsync(string token);

    Task<Result<PartyPageView<PartyInvitation>>> GetInvitationAsync(string token);

    /// <summary>Saves a parent's answers onto the booking. Fails with a message for them when something needs putting right.</summary>
    Task<Result<bool>> ConfirmAsync(string token, ParentAnswers answers);
}
