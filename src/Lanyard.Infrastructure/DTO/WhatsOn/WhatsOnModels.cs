using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.DTO.WhatsOn;

// What a "What's on" entry came from. Not stored, so free to grow.
public enum WhatsOnKind
{
    Party = 0
}

// A labelled moment inside an entry, drawn as a tick on the timeline: "Eat 11:00", "Laser 10:30".
public record WhatsOnMarker(string Label, DateTime AtUtc);

// One thing happening at the venue, in a shape that doesn't care where it came from, so the
// What's on page and widget can show parties and (later) bookings side by side.
public record WhatsOnItem
{
    public required WhatsOnKind Kind { get; init; }
    public required Guid Id { get; init; }

    // "Ava, turning 7" / "Private hire · Sam Jones".
    public required string Title { get; init; }

    // "Ava, 7" / "Sam Jones", where there isn't room for the title.
    public string? ShortTitle { get; init; }

    // The birthday child's name alone, without the age. Null for a private hire.
    public string? ChildName { get; init; }

    // "Play + Laser" / "Laser tag + Play".
    public string? Subtitle { get; init; }

    // Where clicking the entry goes.
    public string? Href { get; init; }

    public required DateTime StartUtc { get; init; }
    public required DateTime EndUtc { get; init; }

    public List<WhatsOnMarker> Markers { get; init; } = [];

    public int Children { get; init; }
    public int? Adults { get; init; }

    // True for a private hire, where Children counts guests of any age.
    public bool CountsGuests { get; init; }

    // It has every room and none of its own (PartyBooking.TakesWholeVenue), so nothing else can be booked
    // alongside it.
    public bool TakesWholeVenue { get; init; }

    // The location's room rules give it the whole venue, so it can't be put in a room instead.
    public bool IsWholeVenueByRule { get; init; }

    public string? Room { get; init; }

    // When it has its room, if that isn't the whole time: a laser party that goes in after its games.
    public DateTime? RoomStartUtc { get; init; }
    public DateTime? RoomEndUtc { get; init; }

    public DateTime InRoomFromUtc => RoomStartUtc ?? StartUtc;
    public DateTime InRoomUntilUtc => RoomEndUtc ?? EndUtc;

    // The location's room rules found it nowhere to go.
    public bool NeedsRoom { get; init; }

    // Why, when it's down to its size: every room its rule would give it is too small, or every room there is.
    public IReadOnlyList<string> RoomsTooSmall { get; init; } = [];
    public bool NoRoomIsBigEnough { get; init; }

    public string? HostName { get; init; }
    public string? AllergyNotes { get; init; }

    public bool IsProvisional { get; init; }
    public bool IsCancelled { get; init; }

    public PartyPaymentStatus? PaymentStatus { get; init; }
    public decimal? BalanceDue { get; init; }

    public PartyMenuType? MenuType { get; init; }

    public DateOnly LocalDate => RotaTime.LocalDate(StartUtc);
}

// Someone on the published rota that day.
public record WhatsOnStaff(string UserId, string Name, string? Position, int? PositionColorIndex, DateTime StartUtc, DateTime EndUtc);

// A session people book tickets for (open play, a disco), as totals. Adults is null when it isn't known, and
// Places when how many it holds was never read.
public record WhatsOnSession(Guid Id, string Name, DateTime StartUtc, DateTime EndUtc, int Bookings, int Children, int? Adults, int? Places)
{
    public int Booked => Children + (Adults ?? 0);

    // Without the adults it would promise places that have gone.
    public int? PlacesLeft => Places is int places && Adults is not null ? Math.Max(0, places - Booked) : null;
}

public record WhatsOnTotals(int Items, int Children, int Adults, int HotFood, int ColdFood, int Unpaid, decimal BalanceDue, int Provisional)
{
    public static WhatsOnTotals Empty { get; } = new(0, 0, 0, 0, 0, 0, 0m, 0);

    // Cancelled entries are listed (when asked for) but never counted.
    public static WhatsOnTotals For(IEnumerable<WhatsOnItem> items)
    {
        List<WhatsOnItem> live = items.Where(x => !x.IsCancelled).ToList();

        return new WhatsOnTotals(
            Items: live.Count,
            Children: live.Sum(x => x.Children),
            Adults: live.Sum(x => x.Adults ?? 0),
            HotFood: live.Count(x => x.MenuType == PartyMenuType.Hot),
            ColdFood: live.Count(x => x.MenuType == PartyMenuType.Cold),
            // Not paid in full yet: unpaid, or only the deposit in.
            Unpaid: live.Count(x => x.PaymentStatus is PartyPaymentStatus.Unpaid or PartyPaymentStatus.DepositPaid),
            BalanceDue: live.Sum(x => x.BalanceDue ?? 0m),
            Provisional: live.Count(x => x.IsProvisional));
    }

    public static WhatsOnTotals Sum(IEnumerable<WhatsOnTotals> days)
    {
        List<WhatsOnTotals> list = days.ToList();

        return new WhatsOnTotals(
            list.Sum(x => x.Items), list.Sum(x => x.Children), list.Sum(x => x.Adults),
            list.Sum(x => x.HotFood), list.Sum(x => x.ColdFood), list.Sum(x => x.Unpaid),
            list.Sum(x => x.BalanceDue), list.Sum(x => x.Provisional));
    }
}

// The kiosk a What's on today widget is showing on. ViewerToken is its proof that it really is that
// kiosk, not somebody who opened the address. StaffMaySee is false on a screen staff sign in on while
// nobody just checked is signed in, which leaves names out whatever the widget says.
public record WhatsOnScreen(Guid WidgetId, Guid ClientId, string? ViewerToken, bool StaffMaySee);

public record WhatsOnDay(DateOnly Date, List<WhatsOnItem> Items, List<WhatsOnStaff> Staff, WhatsOnTotals Totals)
{
    // People, not shifts. Kept apart from Staff so a public screen can have it without the names.
    public int StaffCount { get; init; } = Staff.Select(x => x.UserId).Distinct().Count();

    // For signed-in staff only: PublicWhatsOn leaves them out.
    public List<WhatsOnSession> Sessions { get; init; } = [];

    // Cut down for a screen nobody is signed in to: each entry's head count isn't known.
    public bool IsPublic { get; init; }
}

// Every venue-local day from From to To inclusive, empty days included. Warnings carry a source
// that failed to load, so the rest of the page still shows.
public record WhatsOnRange(int LocationId, DateOnly From, DateOnly To, List<WhatsOnDay> Days, List<string> Warnings)
{
    public WhatsOnTotals Totals => WhatsOnTotals.Sum(Days.Select(x => x.Totals));

    public WhatsOnDay? Day(DateOnly date) => Days.FirstOrDefault(x => x.Date == date);
}
