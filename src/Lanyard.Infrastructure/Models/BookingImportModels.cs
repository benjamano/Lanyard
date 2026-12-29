using System.ComponentModel.DataAnnotations;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Infrastructure.Models
{
    // Per-location setup for importing party bookings from Just Step Online. One row per location,
    // created on first save; no row = disabled. Each Just Step login is scoped to one venue, so the
    // credentials here belong to that one location and the bookings they pull are tagged with it.
    //
    // The password is stored encrypted (ASP.NET Core Data Protection), never in clear, and is never
    // handed back to the browser - the UI only shows whether one is set.
    public class BookingImportSettings : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        // When off, the background sweep skips this location (and "Run now" refuses).
        public bool Enabled { get; set; }

        // The Just Step Online sign-in email for this location.
        [StringLength(256)]
        public string Username { get; set; } = string.Empty;

        // The password, encrypted with IDataProtector. Empty = none set yet.
        public string PasswordProtected { get; set; } = string.Empty;

        // How often the background job imports, in hours (1 = hourly), and the venue-local hours it is
        // allowed to run between - so it doesn't poll Just Step overnight. The window is [start, end):
        // the default 7..23 runs 07:00-22:59 and rests 23:00-06:59. "Run now" ignores both.
        public int FrequencyHours { get; set; } = 1;
        public int ActiveStartHour { get; set; } = 7;
        public int ActiveEndHour { get; set; } = 23;

        // What else to bring in with the parties. All off until someone switches them on.
        public bool ImportHires { get; set; }
        public bool ImportFood { get; set; }
        public bool ImportRequests { get; set; }
        public bool ImportEmail { get; set; }
        public bool ImportSessions { get; set; }

        public DateTime? UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }

        public bool HasPassword => !string.IsNullOrEmpty(PasswordProtected);
    }

    // What one of the external system's party types counts as at a location: a private hire of this kind,
    // or an ordinary party when HireKind is null. A type with no row counts as a party.
    public class BookingImportPartyType : ICompanyOwned
    {
        public const int PartyTypeMaxLength = 200;

        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        // As the external system writes it. Matched ignoring case and spaces at either end.
        [StringLength(PartyTypeMaxLength)]
        public required string PartyType { get; set; }

        public PrivateHireKind? HireKind { get; set; }

        public DateTime UpdateDate { get; set; }
        public string? UpdatedByUserId { get; set; }
    }

    // One run of the booking import for one location: when it ran, how it ended, and how many
    // bookings it brought in. Kept for a retention window then purged, like kiosk self-tests.
    // Runs that failed to sign in are kept too - "the login stopped working" is useful history.
    public class BookingImportRun : ICompanyOwned
    {
        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        public DateTime StartedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }

        public BookingImportRunStatus Status { get; set; }
        public BookingImportTrigger Trigger { get; set; }

        // How many bookings the report returned, and what happened to them.
        public int BookingsSeen { get; set; }
        public int Imported { get; set; }
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }

        [StringLength(500)]
        public string? Error { get; set; }

        // The same for booked sessions, which are read on their own: how many bookings were counted, how
        // many sessions changed, and what went wrong.
        public int SessionsSeen { get; set; }
        public int SessionsChanged { get; set; }

        [StringLength(500)]
        public string? SessionsError { get; set; }

        public TimeSpan? Duration => CompletedAtUtc is DateTime done ? done - StartedAtUtc : null;
    }

    // One session at a location (open play, a disco) and how many are booked into it on the external
    // system. Totals only: who booked is never kept, so nothing about a person may be added here.
    public class BookedSession : ICompanyOwned
    {
        public const int NameMaxLength = 200;

        public Guid Id { get; set; }

        public required int CompanyId { get; set; }
        public Company? Company { get; set; }

        public required int LocationId { get; set; }
        public Location? Location { get; set; }

        [StringLength(50)]
        public required string ExternalSource { get; set; }

        // From the venue's own list of events, never from a booking.
        [StringLength(NameMaxLength)]
        public required string Name { get; set; }

        public required DateTime StartUtc { get; set; }
        public required DateTime EndUtc { get; set; }

        public int Bookings { get; set; }
        public int Children { get; set; }

        // Null when the reports didn't agree on it.
        public int? Adults { get; set; }

        // How many people can be booked in online. The external system only says for today onwards, so it's
        // kept from the last time it was read. Null when it never was.
        public int? Places { get; set; }
        public DateTime? PlacesCheckedUtc { get; set; }

        // What was paid online for the bookings, as one total. Null when it was never read.
        public decimal? Takings { get; set; }

        // False once it's no longer on the external system.
        public bool IsActive { get; set; } = true;

        public DateTime LastImportedUtc { get; set; }
    }
}
