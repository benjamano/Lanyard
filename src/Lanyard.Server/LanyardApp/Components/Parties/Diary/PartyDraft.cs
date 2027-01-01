using System.Globalization;
using System.Net.Mail;
using Lanyard.App.Components.WhatsOn;
using Lanyard.Application.Services.Parties;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Parties.Diary;

public record PartyLocationOption(int Id, string Name);

// The parts of a booking's form. Booking a party shows them over three steps; the party's own page
// opens the ones a card is about.
[Flags]
public enum PartyPart
{
    None = 0,
    Kind = 1,
    When = 2,
    Room = 4,
    Type = 8,
    Child = 16,
    Guests = 32,
    Contact = 64,
    Times = 128,
    Food = 256,
    Allergies = 512,
    Host = 1024,
    Price = 2048,
    Notes = 4096,
    All = 8191
}

// A booking while it's being filled in, in venue-local dates and times. Holds the rules the form
// follows (which times move with the arrival, what has to be there before the next step), so they
// can be tested without rendering.
public sealed class PartyDraft
{
    public static readonly TimeOnly DefaultStart = new(11, 0);

    private readonly PartyBooking? _saved;

    // When the booking was last changed as this form knows it, so a save can tell that the parent has
    // answered since.
    private DateTime? _asOf;

    // The booking as whoever is filling this in last saw it: as it was opened, with what they've been
    // told someone else has changed.
    private PartyBooking? _seen;
    private string _clean;

    private PartyDraft(PartyBooking? saved)
    {
        _saved = saved;
        _asOf = saved?.UpdateDate;
        _seen = saved;
        _clean = string.Empty;
    }

    public bool IsNew => _saved is null;

    public int LocationId { get; set; }
    public PrivateHireKind? HireKind { get; set; }
    public bool Hire => HireKind is not null;

    public DateOnly? Date { get; set; }
    public TimeOnly Start { get; private set; } = DefaultStart;
    public TimeOnly End { get; private set; } = DefaultStart.AddMinutes(120);
    public TimeOnly? Eat { get; private set; }

    /// <summary>The box was emptied. The old time stays for drawing the party, but can't be saved.</summary>
    public bool StartCleared { get; private set; }
    public bool EndCleared { get; private set; }

    public TimeOnly? Laser { get; private set; }

    public string? Room { get; set; }

    // Whether the room was chosen on this form, rather than being the one the party had when it opened.
    private bool _roomChosen;
    private bool RoomChosen => _roomChosen || PartyRooms.Normalise(Room) != PartyRooms.Normalise(_saved?.Room);

    // As PartyBookingMerge.ChosenRoom has it, for the room this form shows.
    private string? ChosenRoom => RoomChosen ? PartyRooms.Normalise(Room) ?? string.Empty : _saved is null ? null : PartyBookingMerge.ChosenRoom(_saved);

    /// <summary>A room picked on the form. At another location it's a different room, even with the same name.</summary>
    public void ChooseRoom(string? room) => (Room, _roomChosen) = (room, _saved is not null && LocationId != _saved.LocationId);

    private PartyRoomSetup? _roomRules;

    /// <summary>The location's room rules, once they're known.</summary>
    public void UseRoomRules(PartyRoomSetup? rules) => _roomRules = rules;

    /// <summary>The room rules give it the whole venue, whatever room was picked.</summary>
    public bool IsWholeVenueByRule => Date is DateOnly day
        && PartyRoomRules.WillTakeWholeVenue(PartyType, HireKind, LocationId, RotaTime.ToUtc(day, Start), RotaTime.ToUtc(day, End), _saved, _roomRules, DateTime.UtcNow);

    public bool TakesWholeVenue => Date is not null && ToBooking().TakesWholeVenue;

    /// <summary>Leaving the room blank gets this party one automatically when it's saved.</summary>
    public bool RoomIsAutomatic => _timings?.AutoRoomEnabled == true && _saved is null && HireKind != PrivateHireKind.LaserTagAndPlay;

    /// <summary>The other location's rooms are different rooms, so it only has one back where it was saved.</summary>
    public void MoveTo(int locationId)
    {
        LocationId = locationId;
        Room = locationId == _saved?.LocationId ? _saved.Room : null;
        _roomChosen = false;
        _roomRules = null;
    }

    public string PartyType { get; set; } = string.Empty;
    public PartyMenuType Menu { get; set; }
    public string? HostUserId { get; set; }

    public string ChildName { get; set; } = string.Empty;
    public int? Turning { get; set; }
    public int? Children { get; set; }
    public int? Adults { get; set; }

    public string ContactName { get; set; } = string.Empty;
    public string ContactPhone { get; set; } = string.Empty;
    public string? ContactEmail { get; set; }

    public string? Allergies { get; set; }
    public string? Notes { get; set; }

    public decimal? Price { get; set; }
    public decimal? Deposit { get; set; }
    public string? PaymentNotes { get; set; }

    /// <summary>Ticked while booking, and recorded as a payment once the booking is saved.</summary>
    public bool DepositPaid { get; set; }

    // A time someone set by hand stops following the location's settings.
    private bool _endSet;
    private bool _eatSet;
    private bool _laserSet;
    private PartyLocationSettings? _timings;

    public bool IsDirty => Snapshot() != _clean;

    // Saved, so there is nothing left to lose by leaving.
    public void MarkSaved() => _clean = Snapshot();

    public static PartyDraft New(int locationId, DateOnly? date, TimeOnly? start, string? room)
    {
        PartyDraft draft = new(null)
        {
            LocationId = locationId,
            Date = date,
            Start = start ?? DefaultStart,
            Room = PartyRooms.Normalise(room)
        };

        draft.Follow();
        draft._clean = draft.Snapshot();

        return draft;
    }

    public static PartyDraft From(PartyBooking saved)
    {
        PartyDraft draft = new(saved)
        {
            LocationId = saved.LocationId,
            HireKind = saved.HireKind,
            Date = RotaTime.LocalDate(saved.StartUtc),
            Start = RotaTime.LocalTime(saved.StartUtc),
            End = RotaTime.LocalTime(saved.EndUtc),
            Eat = saved.EatTimeUtc is DateTime eat ? RotaTime.LocalTime(eat) : null,
            Laser = saved.LaserTagTimeUtc is DateTime laser ? RotaTime.LocalTime(laser) : null,
            Room = saved.Room,
            PartyType = saved.PartyType,
            Menu = saved.MenuType,
            HostUserId = saved.PartyHostUserId,
            ChildName = saved.ChildName,
            Turning = saved.ChildAgeTurning,
            Children = saved.ExpectedChildren,
            Adults = saved.ExpectedAdults,
            ContactName = saved.ContactName,
            ContactPhone = saved.ContactPhone,
            ContactEmail = saved.ContactEmail,
            Allergies = saved.AllergyNotes,
            Notes = saved.Notes,
            Price = saved.TotalPrice,
            Deposit = saved.DepositAmount,
            PaymentNotes = saved.PaymentNotes,

            // A booked party's times only move when someone moves them.
            _endSet = true,
            _eatSet = true,
            _laserSet = true
        };

        draft._clean = draft.Snapshot();

        return draft;
    }

    // The location's own timings, once they're loaded or the location changes.
    public void UseTimings(PartyLocationSettings timings)
    {
        bool dirty = IsDirty;

        _timings = timings;
        Follow();

        // Filling the times in isn't something the person has changed.
        if (!dirty)
        {
            _clean = Snapshot();
        }
    }

    public void SetStart(TimeOnly start)
    {
        TimeSpan moved = start.ToTimeSpan() - Start.ToTimeSpan();
        Start = start;
        StartCleared = false;

        if (IsNew)
        {
            // What was set by hand keeps its distance from the arrival.
            End = _endSet ? Shift(End, moved) : End;
            Eat = _eatSet && Eat is TimeOnly eat ? Shift(eat, moved) : Eat;
            Laser = _laserSet && Laser is TimeOnly laser ? Shift(laser, moved) : Laser;
        }

        Follow();
    }

    public void SetEnd(TimeOnly end) => (End, _endSet, EndCleared) = (end, true, false);

    public void ClearStart() => StartCleared = true;

    public void ClearEnd() => EndCleared = true;

    public void SetEat(TimeOnly? eat) => (Eat, _eatSet) = (eat, true);

    public void SetLaser(TimeOnly? laser) => (Laser, _laserSet) = (laser, true);

    // The usual length, and half an hour either side of it. None that would run past midnight.
    public IReadOnlyList<TimeOnly> EndChoices => [.. new[] { Length - 30, Length, Length + 30 }
        .Where(x => x > 0 && Start.ToTimeSpan().TotalMinutes + x < 24 * 60)
        .Select(x => Start.AddMinutes(x))];

    // What's missing or can't be right in these parts of the form, by field. The booking service has
    // the last word; these put the message under the box it's about.
    public Dictionary<string, string> Check(PartyPart parts)
    {
        Dictionary<string, string> errors = [];

        void When(bool wrong, string field, string message)
        {
            if (wrong)
            {
                errors.TryAdd(field, message);
            }
        }

        if (parts.HasFlag(PartyPart.When))
        {
            When(Date is null, nameof(Date), "Choose a date.");
            When(StartCleared, nameof(Start), "Choose a time.");
            When(EndCleared, nameof(End), "Choose a time.");
            When(End <= Start, nameof(End), "Choose a time after the arrival.");
        }

        if (parts.HasFlag(PartyPart.Child) && !Hire)
        {
            When(string.IsNullOrWhiteSpace(ChildName), nameof(ChildName), "Enter the child's name.");
            When(Turning is < 0 or > 99, nameof(Turning), "Enter an age up to 99.");
        }

        if (parts.HasFlag(PartyPart.Guests))
        {
            When(Children is null or < 1 or > 500, nameof(Children), "Enter a number from 1 to 500.");
            When(Adults is < 0 or > 500, nameof(Adults), "Enter a number up to 500.");
        }

        if (parts.HasFlag(PartyPart.Contact))
        {
            When(string.IsNullOrWhiteSpace(ContactName), nameof(ContactName), "Enter a name.");
            When(string.IsNullOrWhiteSpace(ContactPhone), nameof(ContactPhone), "Enter a phone number.");
            When(!string.IsNullOrWhiteSpace(ContactEmail) && !MailAddress.TryCreate(ContactEmail.Trim(), out _), nameof(ContactEmail), "Enter a full email address.");
        }

        if (parts.HasFlag(PartyPart.Times) && !Hire)
        {
            When(Laser is TimeOnly laser && (laser < Start || laser > End), nameof(Laser), "Choose a time during the party.");
            When(Eat is TimeOnly eat && (eat < Start || eat > End), nameof(Eat), "Choose a time during the party.");
        }

        if (parts.HasFlag(PartyPart.Price))
        {
            When(Price is < 0, nameof(Price), "Enter 0 or more.");
            When(Deposit is < 0, nameof(Deposit), "Enter 0 or more.");
            When(Price is decimal price && Deposit > price, nameof(Deposit), "The deposit is more than the price.");
        }

        return errors;
    }

    // The parts of the form with something to put right.
    public PartyPart PartsToFix() => Enum.GetValues<PartyPart>()
        .Where(x => x is not (PartyPart.None or PartyPart.All) && Check(x).Count > 0)
        .Aggregate(PartyPart.None, (all, x) => all | x);

    /// <summary>What to say when someone else has changed the same things on these parts, so saving would lose theirs. Said once: saving again is a choice.</summary>
    public IReadOnlyList<PartyChangeMissed> ChangesMissed(PartyBooking latest, PartyPart parts, DateTime? parentConfirmedUtc)
    {
        if (_seen is null)
        {
            return [];
        }

        // Each as its form would save it, so that only what a person changed is a change.
        PartyBooking now = AsSaved(latest);
        (now.Location, now.PartyHost) = (latest.Location, latest.PartyHost);

        PartyChangesMissed missed = PartyChangesMissed.Find(ToBooking(), AsSaved(_seen), now, parentConfirmedUtc, Details(parts));

        if (missed.Messages.Count > 0)
        {
            _seen = PartyBookingMerge.Take(missed.Messages.Aggregate(PartyDetails.None, (all, x) => all | x.Details), latest, _seen);
        }

        return missed.Messages;
    }

    private PartyBooking AsSaved(PartyBooking booking)
    {
        PartyDraft draft = From(booking);
        draft._roomRules = _roomRules;

        return draft.ToBooking();
    }

    private static PartyDetails Details(PartyPart parts)
    {
        (PartyPart Parts, PartyDetails Details)[] groups =
        [
            (PlaceParts, PartyDetails.Place),
            (KindParts, PartyDetails.Kind),
            (PartyPart.Guests, PartyDetails.Guests),
            (PartyPart.Contact, PartyDetails.Contact),
            (PartyPart.Price, PartyDetails.Price | PartyDetails.PaymentNotes),
            (PartyPart.Food, PartyDetails.Food),
            (PartyPart.Host, PartyDetails.Host),
            (PartyPart.Allergies, PartyDetails.Allergies),
            (PartyPart.Notes, PartyDetails.Notes)
        ];

        return groups.Where(x => (parts & x.Parts) != PartyPart.None).Aggregate(PartyDetails.None, (all, x) => all | x.Details);
    }

    private const PartyPart PlaceParts = PartyPart.When | PartyPart.Room | PartyPart.Times;
    private const PartyPart KindParts = PartyPart.Kind | PartyPart.Type | PartyPart.Child;

    // What was changed in these parts, on top of the party as it is now, so a save can't put back what
    // someone else has changed since the page was opened. Boxes that only make sense together are taken
    // together, in the same groups as PartyBookingMerge.
    public PartyDraft Onto(PartyBooking latest, PartyPart parts)
    {
        PartyDraft draft = From(latest);
        PartyDraft opened = _seen is null ? draft : From(_seen);

        void Take(PartyPart group, Func<PartyDraft, object?> value, Action copy)
        {
            if ((parts & group) != PartyPart.None && !Equals(value(this), value(opened)))
            {
                copy();
            }
        }

        Take(PlaceParts,
            x => (x.LocationId, x.Date, x.Start, x.End, x.StartCleared, x.EndCleared, (x.Laser, x.Eat, x.ChosenRoom)), () =>
            {
                (draft.LocationId, draft.Date, draft.Start, draft.End) = (LocationId, Date, Start, End);
                (draft.StartCleared, draft.EndCleared) = (StartCleared, EndCleared);
                (draft.Laser, draft.Eat) = (Laser, Eat);

                // A room set automatically since is kept, unless it's at another location.
                if (RoomChosen || latest.LocationId != LocationId
                    || (_saved is not null && PartyBookingMerge.ChosenRoom(latest) != PartyBookingMerge.ChosenRoom(_saved)))
                {
                    (draft.Room, draft._roomChosen) = (Room, RoomChosen);
                }
            });
        Take(KindParts, x => (x.HireKind, Text(x.PartyType), Text(x.ChildName), x.Turning),
            () => (draft.HireKind, draft.PartyType, draft.ChildName, draft.Turning) = (HireKind, PartyType, ChildName, Turning));
        Take(PartyPart.Guests, x => (x.Children, x.Adults), () => (draft.Children, draft.Adults) = (Children, Adults));
        Take(PartyPart.Contact, x => (Text(x.ContactName), Text(x.ContactPhone), Text(x.ContactEmail)),
            () => (draft.ContactName, draft.ContactPhone, draft.ContactEmail) = (ContactName, ContactPhone, ContactEmail));
        Take(PartyPart.Food, x => x.Menu, () => draft.Menu = Menu);
        Take(PartyPart.Host, x => x.HostUserId, () => draft.HostUserId = HostUserId);

        // A host works at one location, so one chosen since at the old location doesn't move with the party.
        if (draft.LocationId != latest.LocationId)
        {
            draft.HostUserId = HostUserId;
        }

        Take(PartyPart.Price, x => (x.Price, x.Deposit), () => (draft.Price, draft.Deposit) = (Price, Deposit));
        Take(PartyPart.Price, x => Text(x.PaymentNotes), () => draft.PaymentNotes = PaymentNotes);
        Take(PartyPart.Notes, x => Text(x.Notes), () => draft.Notes = Notes);

        if (parts.HasFlag(PartyPart.Allergies) && !PartyBooking.SameAllergies(Allergies, opened.Allergies))
        {
            draft.Allergies = Allergies;
        }

        // These are what a parent can answer on their page.
        if ((parts & (PartyPart.Guests | PartyPart.Allergies)) != PartyPart.None)
        {
            draft._asOf = _asOf;
        }

        return draft;
    }

    // Only when Check has nothing to say about When: without a date there is nowhere to put it.
    public PartyBooking ToBooking()
    {
        DateOnly day = Date ?? throw new InvalidOperationException("The party has no date yet.");
        bool wholeVenue = IsWholeVenueByRule;
        string type = PartyRoomRules.SavedType(PartyType, HireKind, _saved);

        return new PartyBooking
        {
            Id = _saved?.Id ?? Guid.Empty,
            CompanyId = _saved?.CompanyId ?? 0,
            LocationId = LocationId,
            HireKind = HireKind,
            StartUtc = RotaTime.ToUtc(day, Start),
            EndUtc = RotaTime.ToUtc(day, End),
            EatTimeUtc = Eat is TimeOnly eat ? RotaTime.ToUtc(day, eat) : null,
            LaserTagTimeUtc = Laser is TimeOnly laser ? RotaTime.ToUtc(day, laser) : null,
            Room = wholeVenue ? null : Room,
            RoomSource = wholeVenue ? PartyRoomSource.WholeVenue : RoomChosen ? PartyRoomSource.Person
                // It had the whole venue for being another type.
                : _saved is { RoomSource: PartyRoomSource.WholeVenue } && (_saved.PartyType != type || _saved.HireKind != HireKind) ? PartyRoomSource.Automatic
                : _saved?.RoomSource ?? PartyRoomSource.NotChosen,
            PartyType = type,
            MenuType = Menu,
            PartyHostUserId = HostUserId,
            ChildName = ChildName,
            ChildAgeTurning = Turning,
            ExpectedChildren = Children ?? 0,
            ExpectedAdults = Adults,
            ContactName = ContactName,
            ContactPhone = ContactPhone,
            ContactEmail = ContactEmail,
            AllergyNotes = Allergies,
            Notes = Notes,
            TotalPrice = Price,
            DepositAmount = Deposit,
            PaymentNotes = PaymentNotes,
            UpdateDate = _asOf
        };
    }

    // How it's drawn in the diary while it's being booked. Null until it has a day and a length.
    public WhatsOnItem? ToItem(PartyRoomSetup? roomRules = null)
    {
        if (Date is null || End <= Start)
        {
            return null;
        }

        WhatsOnItem item = PartyWhatsOnSource.ToItem(ToBooking(), roomRules);
        string blank = Hire ? "New hire" : "New party";
        bool named = !string.IsNullOrWhiteSpace(Hire ? ContactName : ChildName);

        // Nothing about it is known to be owed, eaten or allergic yet: just where it goes.
        return item with
        {
            Title = named ? item.Title : blank,
            ShortTitle = named ? item.ShortTitle : blank,
            Markers = [],
            BalanceDue = null,
            AllergyNotes = null
        };
    }

    // "Sat 16 Jan, 12:30–14:30, Party room 3".
    public string? Summary => Date is not DateOnly date ? null : string.Join(", ", new[]
    {
        date.ToString("ddd d MMM", RotaFormat.Uk),
        $"{Start:HH\\:mm}–{End:HH\\:mm}",
        IsWholeVenueByRule ? "Whole venue" : PartyRooms.Normalise(Room)
    }.Where(x => x is not null));

    public static string TimeText(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static TimeOnly? ParseTime(string? value) =>
        TimeOnly.TryParse(value, CultureInfo.InvariantCulture, out TimeOnly time) ? time : null;

    private int Length => _timings?.DefaultLengthMinutes ?? 120;

    // Fills in whichever of the finish, eating and laser tag times nobody has set by hand.
    private void Follow()
    {
        if (!_endSet)
        {
            End = Start.AddMinutes(Length);
        }

        if (!_eatSet)
        {
            Eat = _timings?.EatTimeOffsetMinutes is int eat ? Start.AddMinutes(eat) : null;
        }

        if (!_laserSet)
        {
            Laser = _timings?.LaserTagOffsetMinutes is int laser ? Start.AddMinutes(laser) : null;
        }
    }

    private static string Text(string? value) => value?.Trim() ?? string.Empty;

    private static TimeOnly Shift(TimeOnly time, TimeSpan by) => time.Add(by);

    private string Snapshot() => string.Join('\u001f', LocationId, HireKind, Date, Start, End, StartCleared, EndCleared, Eat, Laser, PartyRooms.Normalise(Room), PartyType, Menu,
        HostUserId, ChildName, Turning, Children, Adults, ContactName, ContactPhone, ContactEmail, Allergies, Notes, Price, Deposit, PaymentNotes, DepositPaid);
}
