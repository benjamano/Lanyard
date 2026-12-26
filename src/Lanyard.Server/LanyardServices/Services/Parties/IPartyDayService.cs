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

    // The board for a kiosk screen, which renders signed out, so the dashboard's company stands in for
    // the viewer. Children's names only when the company lets screens show them; never phone numbers,
    // notes or who hired the venue, and allergies only when asked for. No location means the company's
    // only one.
    Task<Result<PartyDayScreen>> GetScreenAsync(int companyId, int? locationId, bool showAllergies);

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
