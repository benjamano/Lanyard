using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Parties;

// Today's parties as they happen. Unlike the rest of Parties it's for everyone who works at the
// location, because party hosts are usually staff: an Admin may use any location, anyone else the
// one they signed in under.
public interface IPartyDayService
{
    Task<Result<PartyDayBoard>> GetTodayAsync(LocationScope scope, int locationId);

    // What GetScreenAsync says when something went wrong, rather than when the screen may not show it.
    const string ScreenNotLoaded = "Couldn't load today's parties.";

    // The board for a dashboard. A kiosk's renders signed out (no viewer), so the dashboard's company
    // stands in for them. Children's names and ages, and that a party has allergies, only when asked
    // for, and only for somebody signed in at the location, or a kiosk that proves which one it is, is
    // set to the location and has them switched on in the saved widget. Never what the allergies are,
    // phone numbers, notes or who hired the venue. No location means the viewer's, or the company's only one.
    Task<Result<PartyDayScreen>> GetScreenAsync(LocationScope? viewer, PartyDayKiosk? kiosk, int companyId, int? locationId, bool showNames, bool showAllergies);

    // Marks the party's next step as done now. Marking one somebody has just marked is fine; one
    // that isn't next is refused.
    Task<Result<PartyDayParty>> MarkAsync(LocationScope scope, Guid bookingId, PartyDayStepKind step, string actingUserId);

    // Takes back the last step marked.
    Task<Result<PartyDayParty>> UndoAsync(LocationScope scope, Guid bookingId, PartyDayStepKind step, string actingUserId);

    // How late the party is running in all, 0 for on time. Moves the steps still to come.
    Task<Result<PartyDayParty>> SetDelayAsync(LocationScope scope, Guid bookingId, int minutes, string actingUserId);
}

// Tells open Party day pages that something was marked at a location. Same in-process pattern as
// IShiftClaimEventBus.
public interface IPartyDayEventBus
{
    event Action<int>? OnChanged;

    void Publish(int locationId);
}

public class PartyDayEventBus : IPartyDayEventBus
{
    public event Action<int>? OnChanged;

    public void Publish(int locationId) => OnChanged?.Invoke(locationId);
}
