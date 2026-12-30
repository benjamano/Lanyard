namespace Lanyard.Infrastructure.Enum;

// Stored as ints - never renumber.
public enum PartyBookingStatus
{
    Booked = 0,
    Cancelled = 1
}

// Who decided a party's room. Automatic rooms only ever move parties that aren't Person, so a room (or
// "no room yet") that someone chose stays as they left it, unless the party's rule gives it the whole venue.
// WholeVenue is a party that one of the location's rules gives every room to, so it has no room of its own. Stored as ints - never renumber.
public enum PartyRoomSource
{
    NotChosen = 0,
    Automatic = 1,
    Person = 2,
    WholeVenue = 3
}

// What a private hire is for. A booking with no hire kind is a kids' party. Stored as ints - never
// renumber.
public enum PrivateHireKind
{
    PlayOnly = 0,
    LaserTagAndPlay = 1,
    LaserTagOnly = 2
}

public static class PrivateHireKindExtensions
{
    public static string Label(this PrivateHireKind kind) => kind switch
    {
        PrivateHireKind.PlayOnly => "Play only",
        PrivateHireKind.LaserTagAndPlay => "Laser tag + Play",
        PrivateHireKind.LaserTagOnly => "Laser tag only",
        _ => kind.ToString()
    };

    public static IReadOnlyList<PrivateHireKind> All { get; } = [PrivateHireKind.PlayOnly, PrivateHireKind.LaserTagAndPlay, PrivateHireKind.LaserTagOnly];
}

// The food ordered on an imported booking. None means the import looked and found none. Both means some of
// each, so staff choose the food sheet.
public enum ImportedPartyFood
{
    None = 0,
    Hot = 1,
    Cold = 2,
    Both = 3
}

// Which food sheet the party gets: the hot meal tally sheet or the cold sandwich sheet.
public enum PartyMenuType
{
    Hot = 0,
    Cold = 1
}

// Worked out from the booking's payment dates, not stored.
public enum PartyPaymentStatus
{
    Unpaid,
    DepositPaid,
    PaidInFull
}

// What a menu item is, which decides where it prints. Stored as ints - never renumber.
public enum PartyMenuItemKind
{
    // A hot meal: a block on the hot food sheet, with its allergens printed under it.
    HotMain = 0,

    // A side or vegetable choice offered with every hot meal (peas, beans, sweetcorn).
    HotSide = 1,

    // A sandwich filling on the cold food sheet.
    Sandwich = 2,

    // Everything else in a cold party box (crisps, jelly, raisins, bread). Printed only in the
    // cold sheet's allergy panel.
    ColdExtra = 3
}

// The printouts a party can produce. Pack is all of them in one PDF, for a single print.
public enum PartyDocumentType
{
    ReservedCard,
    FoodSheet,
    Voucher,
    FeedbackForm,
    Pack
}

// The printouts drawn on a company's own artwork. Stored as ints - never renumber.
public enum PartyArtworkDocument
{
    Voucher = 0,
    FeedbackForm = 1,
    ReservedCard = 2,
    LaserCertificate = 3
}

// What goes in a box on the artwork.
public enum PartyTemplateFieldKind
{
    PresentedTo,
    PartyDate,
    ExpiryDate,
    AuthorisedBy,
    PartyName,
    PartyHost,
    ChildAge,
    ChildName,
    ArrivalTime,
    Room,
    CertificateTitle,
    GunName,
    Score
}

public enum PartyTemplateFont
{
    Standard = 0,

    // Chewy, the rounded hand-lettered face Play2Day's artwork is set in.
    Handwritten = 1
}

public enum PartyTextAlign
{
    Left,
    Centre
}
