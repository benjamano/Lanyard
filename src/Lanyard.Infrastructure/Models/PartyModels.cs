using System.ComponentModel.DataAnnotations.Schema;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.Models
{
    // A kids' party booked at a location. Free-form on purpose: there are no packages, the
    // manager just types in what was agreed. The fields mirror the venue's paper weekend party
    // sheet and the header of the food sheets, which are generated from this row.
    //
    // Every instant is UTC and read back in venue-local time through RotaTime, the same as Shift.
    // Room, LaserTagTimeUtc and PartyHostUserId are what the future staff day-timeline will read to
    // put the party room, laser tag slot and host on the plan for the day.
    //
    // Holds a parent's contact details and a child's name, so it's personal data about people
    // who aren't Lanyard users.
    public class PartyBooking : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        // Arrival and finish.
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }

        public DateTime? EatTimeUtc { get; set; }
        public DateTime? LaserTagTimeUtc { get; set; }

        // Free text, e.g. "Play", "Lazer + Play", "Play + Inflatable". The form suggests values
        // used before so the list stays consistent without anyone having to maintain it.
        public string PartyType { get; set; } = string.Empty;

        public string ChildName { get; set; } = string.Empty;
        public int? ChildAgeTurning { get; set; }

        public string ContactName { get; set; } = string.Empty;
        public string ContactPhone { get; set; } = string.Empty;
        public string? ContactEmail { get; set; }

        public int ExpectedChildren { get; set; }
        public int? ExpectedAdults { get; set; }

        public string? Room { get; set; }
        public PartyRoomSource RoomSource { get; set; }

        [NotMapped]
        public bool HasAutomaticRoom => RoomSource == PartyRoomSource.Automatic && !string.IsNullOrWhiteSpace(Room);

        public PartyMenuType MenuType { get; set; }

        public string? PartyHostUserId { get; set; }
        public UserProfile? PartyHost { get; set; }

        public string? AllergyNotes { get; set; }
        public string? Notes { get; set; }

        public static bool SameAllergies(string? a, string? b) => (a ?? string.Empty).Trim() == (b ?? string.Empty).Trim();

        public decimal? TotalPrice { get; set; }
        public decimal? DepositAmount { get; set; }
        public DateTime? DepositPaidUtc { get; set; }
        public DateTime? BalancePaidUtc { get; set; }
        public string? PaymentNotes { get; set; }

        // Set when the whole venue (or the play area / laser tag) is hired out rather than a kids'
        // party being booked: the child, food and printout fields don't apply, and Party staffing
        // has its own lines for each kind of hire.
        public PrivateHireKind? HireKind { get; set; }

        public bool IsPrivateHire => HireKind is not null;

        // It has every room and none of its own: a Laser tag + Play hire always does, and so does a party that
        // one of the location's room rules gives the whole venue. Where no rule says so, choosing a room for it
        // takes it out of the rest.
        public bool TakesWholeVenue => string.IsNullOrWhiteSpace(Room)
            && (RoomSource == PartyRoomSource.WholeVenue || HireKind == PrivateHireKind.LaserTagAndPlay);

        // "Ava's party" / "Private hire: Laser tag + Play".
        public string DisplayName => HireKind is PrivateHireKind kind
            ? $"Private hire: {kind.Label()}"
            : string.IsNullOrWhiteSpace(ChildName) ? "Party" : $"{ChildName}'s party";

        // Cancelling is the soft delete: a cancelled party stays on record and can be reinstated.
        public PartyBookingStatus Status { get; set; }

        public DateTime CreateDate { get; set; }
        public string CreateByUserId { get; set; } = string.Empty;
        public DateTime? UpdateDate { get; set; }
        public string? UpdateByUserId { get; set; }

        // Set when this booking was brought in from an external system (e.g. "JustStepOnline")
        // rather than entered by hand. ExternalRef is that system's own booking reference and, with
        // the source and location, is what a re-import matches on so it updates instead of duplicating.
        // Null source = a normal hand-entered Lanyard party.
        public string? ExternalSource { get; set; }
        public string? ExternalRef { get; set; }

        // The external booking is still provisional (a hold not yet confirmed). Shown with a badge so
        // staff can tell held bookings apart from confirmed ones.
        public bool ExternalIsProvisional { get; set; }

        public DateTime? ExternalLastImportedUtc { get; set; }

        // When the booking was made on the external system. CreateDate is only when it was first imported.
        public DateTime? ExternalBookedAtUtc { get; set; }

        // When that was last looked up, so a party it isn't known for isn't asked about on every import.
        public DateTime? ExternalBookedAtCheckedUtc { get; set; }

        // What the external system last said, so that what a person chose here stays until it says
        // something else. HireKind and MenuType hold what the party uses.
        public PrivateHireKind? ExternalHireKind { get; set; }
        public ImportedPartyFood? ExternalFood { get; set; }

        // How far behind the party is running on the day, set from Party day. It moves what's still to
        // come there and leaves the booked times alone. It only counts while the party still starts at
        // DelayStartUtc, so a party booked for another time is on time again.
        public int DelayMinutes { get; set; }
        public DateTime? DelayStartUtc { get; set; }

        public bool IsImported => ExternalSource is not null;

        public PartyPaymentStatus PaymentStatus =>
            BalancePaidUtc is not null ? PartyPaymentStatus.PaidInFull
            : DepositPaidUtc is not null ? PartyPaymentStatus.DepositPaid
            : PartyPaymentStatus.Unpaid;

        public decimal? BalanceDue =>
            BalancePaidUtc is not null ? 0m
            : TotalPrice is decimal total ? Math.Max(0m, total - (DepositPaidUtc is not null ? DepositAmount ?? 0m : 0m)) : null;
    }

    // What a customer typed when they booked on the external system. It can mention a child's allergies
    // or health, so only the party's own page shows it, to signed-in staff. It has its own table so that
    // nothing that loads a PartyBooking (kiosks, printouts, the parent's page, agents) has it to show.
    // Never log it. The text is deleted 30 days after the party, or when the party is cancelled.
    public class PartyBookingRequest : ICompanyOwned
    {
        public const int MaxLength = 1000;

        public required Guid PartyBookingId { get; set; }
        public PartyBooking? PartyBooking { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public string? Text { get; private set; }

        public DateTime? ReadUtc { get; private set; }
        public string? ReadByUserId { get; private set; }

        // Different text hasn't been read by anyone yet. Null deletes it.
        public bool SetText(string? text)
        {
            if (Text == text)
            {
                return false;
            }

            (Text, ReadUtc, ReadByUserId) = (text, null, null);
            return true;
        }

        public void MarkRead(DateTime now, string userId) => (ReadUtc, ReadByUserId) = (now, userId);

        // It has still been read, once the account of whoever read it is erased.
        public void ForgetReader() => ReadByUserId = null;
    }

    // Something that happened at a party on the day ("arrived at 10:41"), marked from Party day. Kept
    // apart from the booking, which the Just Step import rewrites. Day is the venue-local day it was
    // marked for, so marks don't follow a party that is moved. Undo sets IsActive to false.
    public class PartyDayStep : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required Guid PartyBookingId { get; set; }
        public PartyBooking? PartyBooking { get; set; }

        public DateOnly Day { get; set; }

        public PartyDayStepKind Step { get; set; }

        public DateTime DoneUtc { get; set; }
        public string DoneByUserId { get; set; } = string.Empty;

        public bool IsActive { get; set; } = true;
        public DateTime? UndoneUtc { get; set; }
        public string? UndoneByUserId { get; set; }
    }

    // A laser game that belongs to a party, added on Party day or by Lanyard, to print a certificate from.
    // Only which game and which party: never who had which gun. One game can be at two parties. Removing
    // it sets IsActive to false, and Lanyard never adds a removed game back. Rows are deleted for good 30
    // days after the party; the game itself never is.
    public class PartyLaserGame : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required Guid PartyBookingId { get; set; }
        public PartyBooking? PartyBooking { get; set; }

        public required Guid GameResultId { get; set; }
        public GameResult? GameResult { get; set; }

        // Lanyard added it, not a person, so AddedByUserId is null.
        public bool IsAutomatic { get; set; }

        public DateTime AddedUtc { get; set; }
        public string? AddedByUserId { get; set; }

        public bool IsActive { get; set; } = true;
        public DateTime? RemovedUtc { get; set; }
        public string? RemovedByUserId { get; set; }

        // Adding it was undone, which doesn't say it was the wrong game, so it can be suggested again.
        public bool IsUndone { get; set; }
    }

    // How many extra staff a kind of party needs on the rota: "a Lazer + Play party needs 2 more
    // Party Hosts". They work the whole template shift the party falls in (09:00-14:00 for a 10:00
    // party) and do the party as part of it; Auto-build adds them for every booked party. PartyType is matched to the booking's free-text type
    // ignoring case and spaces at either end; null is the rule for any type that has no rules of
    // its own. A type can have several rules, one per position. Archived (IsActive = false) rather
    // than deleted, like the rest of the rota setup.
    public class PartyStaffingRule : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        public string? PartyType { get; set; }

        // Set for a private hire's staffing (PartyType is then null). Hires only use these lines, and
        // a kids' party never does.
        public PrivateHireKind? HireKind { get; set; }

        public required Guid StaffPositionId { get; set; }
        public StaffPosition? StaffPosition { get; set; }

        public int StaffCount { get; set; } = 1;

        public bool IsActive { get; set; } = true;

        public DateTime UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }

        public bool Matches(string? partyType) =>
            string.Equals(Normalise(PartyType), Normalise(partyType), StringComparison.OrdinalIgnoreCase);

        public static string? Normalise(string? partyType) =>
            string.IsNullOrWhiteSpace(partyType) ? null : partyType.Trim();

        // The rules that apply to a booking: a private hire's lines for that kind of hire, or a kids'
        // party's lines for its type (or the default ones).
        public static List<PartyStaffingRule> For(IEnumerable<PartyStaffingRule> rules, PartyBooking booking) =>
            booking.HireKind is PrivateHireKind kind
                ? rules.Where(x => x.IsActive && x.HireKind == kind).ToList()
                : For(rules, booking.PartyType);

        // The rules that apply to a kids' party of this type: its own, or the default ones if it has none.
        public static List<PartyStaffingRule> For(IEnumerable<PartyStaffingRule> rules, string? partyType)
        {
            List<PartyStaffingRule> active = rules.Where(x => x.IsActive && x.HireKind is null).ToList();
            List<PartyStaffingRule> own = Normalise(partyType) is null ? [] : active.Where(x => x.PartyType is not null && x.Matches(partyType)).ToList();

            return own.Count > 0 ? own : active.Where(x => x.PartyType is null).ToList();
        }
    }

    // One of a location's rules for automatic rooms. The lowest SortOrder that matches a party is its rule,
    // and also gets first pick of the rooms. Removed rules have IsActive false.
    public class PartyRoomRule : ICompanyOwned
    {
        public const int WordsMaxLength = 200;

        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        public int SortOrder { get; set; }

        // The rule matches a party whose type has one of these words (separated by commas), or any private
        // hire when AnyPrivateHire is on. AllOthers is the last rule, for every party no other rule matches.
        public string? Words { get; set; }
        public bool AnyPrivateHire { get; set; }
        public bool AllOthers { get; set; }

        // What its parties get: the whole venue, or the first free one of these rooms. The ids are PartyRooms;
        // one that has been removed is skipped.
        public bool WholeVenue { get; set; }
        public List<Guid> RoomIds { get; set; } = [];

        // When they have the room: from this long after they arrive, for this long. Null is until they leave.
        public int FromMinutes { get; set; }
        public int? ForMinutes { get; set; }

        public bool IsActive { get; set; } = true;

        public DateTime UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }
    }

    // Per-location party rules. One row per location, created on first save; no row = the defaults.
    public class PartyLocationSettings
    {
        public Guid Id { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        // The booking form fills these in from the arrival time, so the manager only types the
        // arrival. Null offsets leave that box empty. A time the manager changes by hand is left
        // alone after that, and editing an existing party never moves its times.
        public int DefaultLengthMinutes { get; set; } = 120;
        public int? EatTimeOffsetMinutes { get; set; }
        public int? LaserTagOffsetMinutes { get; set; }

        // Automatic rooms, from the location's PartyRoomRules. AutoRoomSinceUtc is when the rules were last
        // saved for new bookings only, so parties booked before then stay as they are; null covers them all.
        // AutoRoomClearMinutes is how long a room needs between two parties.
        public bool AutoRoomEnabled { get; set; }
        public DateTime? AutoRoomSinceUtc { get; set; }
        public int AutoRoomClearMinutes { get; set; } = 30;

        // A party plays laser tag when its type has one of these words (separated by commas). Null is any type.
        public string? LaserPartyWords { get; set; }

        // How many games a party that shares the arena plays. One with the arena to itself has every game.
        public int LaserGamesPerParty { get; set; } = 2;

        // Lanyard adds a finished game to the party that played it when only one could have. LaserGamesAddedUntilUtc
        // is the end of the last game it has looked at, so each is looked at once, whatever happens in between.
        public bool AddLaserGamesAutomatically { get; set; }
        public DateTime? LaserGamesAddedUntilUtc { get; set; }

        public const int LaserPartyWordsMaxLength = 200;
        public const int MaxLaserGamesPerParty = 20;

        // What the parent page and invitation say about the venue. A parent can change their answers
        // until 18:00 this many days before the party.
        public int ParentChangesDaysBefore { get; set; } = 2;
        public string? VenuePhone { get; set; }
        public string? VenueAddress { get; set; }
        public string? WhatToBring { get; set; }

        public DateTime UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }
    }

    // The two private links for one party: the parent's own page, where they confirm numbers and
    // allergies, and the invitation they send to guests, which can't change anything. Whoever has a
    // token can open its page, so never log one. Turning a link off sets IsActive to false; a new one
    // gets new tokens.
    public class PartyParentLink : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required Guid PartyBookingId { get; set; }
        public PartyBooking? PartyBooking { get; set; }

        public required string ParentToken { get; set; }
        public required string InviteToken { get; set; }

        public bool IsActive { get; set; } = true;
        public DateTime? TurnedOffUtc { get; set; }
        public string? TurnedOffByUserId { get; set; }

        // When staff last sent or copied it.
        public DateTime SentUtc { get; set; }
        public string SentByUserId { get; set; } = string.Empty;

        public DateTime? ConfirmedUtc { get; set; }

        // The numbers on the booking before the parent confirmed. Theirs replace them there, so every
        // screen and printout uses the same ones.
        public int? BookedChildren { get; set; }
        public int? BookedAdults { get; set; }

        // What the parent said, which staff or an import can change on the booking afterwards.
        public int? ConfirmedChildren { get; set; }
        public int? ConfirmedAdults { get; set; }

        // The parent's own part of PartyBooking.AllergyNotes, kept so changing it never touches what
        // staff typed. Deleted with the booking's, 30 days after the party.
        public string? AllergyNotes { get; set; }
        public bool AllergiesGiven { get; set; }

        // When they ticked the box agreeing to the venue using it.
        public DateTime? AllergyConsentUtc { get; set; }
    }

    // One room (or set of tables) parties are held in at a location, in the order the diary shows them
    // as columns. PartyBooking.Room stays free text and is matched to Name through PartyRooms, so a
    // party can still be somewhere that isn't on the list.
    public class PartyRoom
    {
        public Guid Id { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        public string Name { get; set; } = string.Empty;

        public const int MaxChildrenLimit = 500;

        // The most children automatic rooms put in it. Null is no limit.
        public int? MaxChildren { get; set; }

        public int SortOrder { get; set; }

        public bool IsActive { get; set; } = true;

        public DateTime CreateDate { get; set; }
        public DateTime? UpdateDate { get; set; }
        public string? UpdateByUserId { get; set; }
    }

    // One line of a location's party menu. The food sheets are printed from these, so changing an
    // allergen here changes the next sheet printed - nothing is copied onto bookings.
    public class PartyMenuItem
    {
        public Guid Id { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        public PartyMenuItemKind Kind { get; set; }

        public string Name { get; set; } = string.Empty;

        // Printed next to the name, e.g. "with chips". Hot meals only.
        public string? Description { get; set; }

        // e.g. "Contains: Gluten, Wheat, Soya". Printed on the food sheets as written.
        public string? AllergenText { get; set; }

        public int SortOrder { get; set; }

        public bool IsActive { get; set; } = true;

        public DateTime CreateDate { get; set; }
        public DateTime? UpdateDate { get; set; }
        public string? UpdateByUserId { get; set; }
    }

    // A company's own artwork for a printout (voucher or feedback form), with where to print each
    // value on it. One row per company per document; no row = Lanyard's standard design. Company-
    // wide rather than per location: it's the company's branding, the same at every venue.
    public class PartyDocumentTemplate : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public PartyArtworkDocument Document { get; set; }

        // A PNG or JPEG of the blank artwork (boxes empty), filling the page. QuestPDF can't draw a
        // PDF onto a page, so the artwork has to be an image. Null = the standard design.
        public Guid? ArtworkFileId { get; set; }

        // The artwork's printed size. The voucher and feedback form are A5 portrait at Play2Day; the
        // reserved table card starts as A5 landscape.
        public decimal WidthMm { get; set; } = 148;
        public decimal HeightMm { get; set; } = 210;

        public PartyTemplateFont Font { get; set; } = PartyTemplateFont.Handwritten;

        // JSON list of PartyTemplateField - the boxes on the artwork. See PartyTemplateFields.
        public string FieldsJson { get; set; } = "[]";

        // Vouchers only: how long the free return is valid from the party date.
        public int VoucherValidityMonths { get; set; } = 12;

        public DateTime UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }
    }
}
