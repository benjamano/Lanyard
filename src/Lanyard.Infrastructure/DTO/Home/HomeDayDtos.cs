namespace Lanyard.Infrastructure.DTO.Home;

// Everything the Home page draws for one location's day. Nothing in here depends on the time of
// day it was loaded: what has started, who is late and what is still open are worked out from the
// clock as the page moves on (HomeDayRules), so one load stays right for minutes.
public sealed record HomeDay
{
    public required int LocationId { get; init; }
    public required string LocationName { get; init; }

    public required HomeOpening Opening { get; init; }

    public bool ShowsRota { get; init; }
    public bool ShowsParties { get; init; }
    public bool ShowsChecklists { get; init; }

    public required HomeBoard Today { get; init; }

    // The next day the location opens, drawn instead of today when it's closed with nothing on.
    public HomeBoard? NextOpenDay { get; init; }

    // Kiosks at the location, to match running laser games against.
    public IReadOnlyList<Guid> KioskIds { get; init; } = [];

    // Set only while the location has never had a published shift.
    public HomeSetup? Setup { get; init; }
}

// Hours for one day at one location. Opens/Closes are null on a day it's closed.
public sealed record HomeOpening(bool HoursSet, DateTime? OpensUtc, DateTime? ClosesUtc, DateTime? NextOpensUtc);

public sealed record HomeSetup(bool HasOpeningHours, bool HasStaff, bool HasKiosk);

public sealed record HomeBoard
{
    public required DateOnly Date { get; init; }

    public DateTime? OpensUtc { get; init; }
    public DateTime? ClosesUtc { get; init; }

    public IReadOnlyList<HomeShift> Shifts { get; init; } = [];
    public IReadOnlyList<HomeGap> Gaps { get; init; } = [];
    public IReadOnlyList<HomeParty> Parties { get; init; } = [];
    public IReadOnlyList<HomeGame> Games { get; init; } = [];
    public IReadOnlyList<HomeChecklist> Checklists { get; init; } = [];

    // How long after a shift starts someone who hasn't clocked in counts as late. Null where nobody
    // could have clocked in (no terminal at the location, or the company switched the check off).
    public int? LateAfterMinutes { get; init; }

    public bool IsEmpty => Shifts.Count == 0 && Gaps.Count == 0 && Parties.Count == 0 && Games.Count == 0 && Checklists.Count == 0;
}

public sealed record HomeShift(
    Guid Id, string UserId, string FirstName, string LastName, string Name,
    string Position, int PositionOrder, DateTime StartUtc, DateTime EndUtc, bool HasClockedIn);

// A published shift nobody is on. AskedBy is who has a pick-up request waiting for a decision.
public sealed record HomeGap(Guid ShiftId, string Position, int PositionOrder, DateTime StartUtc, DateTime EndUtc, IReadOnlyList<string> AskedBy);

public sealed record HomeParty(
    Guid Id, string Title, string? Room, DateTime StartUtc, DateTime EndUtc,
    int Children, bool IsPrivateHire, string? HostName, string? Allergies, DateTime? LaserTagUtc);

public sealed record HomeGame(DateTime StartUtc, DateTime EndUtc);

public sealed record HomeChecklist(string Name, DateTime DueUtc, int Done, int Total)
{
    public bool IsDone => Total > 0 && Done >= Total;
}

// One of the locations an Admin can switch Home to.
public sealed record HomeLocation(int Id, string Name, HomeOpening Opening, int WorkingNow, int OpenAlerts);

// Someone on the same shift as the person looking. A name and times only, by design: all staff see
// this, so nothing a manager alone should know may be added to it.
public sealed record HomeColleague(string FirstName, string LastName, string Name, DateTime StartUtc, DateTime EndUtc);
