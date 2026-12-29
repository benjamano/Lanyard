using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.BookingImport;

// What the import page shows for a location's setup. The password itself is never returned; only
// whether one is stored.
public sealed record BookingImportSettingsView(
    int LocationId,
    bool Enabled,
    string Username,
    bool HasPassword,
    int FrequencyHours,
    int ActiveStartHour,
    int ActiveEndHour,
    DateTime? UpdateDate);

// A saved change from the import page. NewPassword is null/blank to keep the stored one.
public sealed record BookingImportSettingsInput(
    int LocationId,
    bool Enabled,
    string Username,
    string? NewPassword,
    int FrequencyHours,
    int ActiveStartHour,
    int ActiveEndHour);

// What else a location brings in with its parties, and what each of its Just Step party types counts as.
public sealed record BookingImportChoicesView(
    int LocationId,
    bool Hires,
    bool Food,
    bool Requests,
    bool Email,
    bool Sessions,
    int UpcomingSessionBookings,
    IReadOnlyList<BookingImportTypeView> Types);

// HireKind is null for an ordinary party. Upcoming is how many booked parties still to come have the type.
public sealed record BookingImportTypeView(string PartyType, PrivateHireKind? HireKind, int Upcoming);

// Types holds only the ones to change.
public sealed record BookingImportChoicesInput(
    int LocationId,
    bool Hires,
    bool Food,
    bool Requests,
    bool Email,
    bool Sessions,
    IReadOnlyList<BookingImportTypeInput> Types);

public sealed record BookingImportTypeInput(string PartyType, PrivateHireKind? HireKind);

// One run for the history list.
public sealed record BookingImportRunView(
    Guid Id,
    int LocationId,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc,
    BookingImportRunStatus Status,
    BookingImportTrigger Trigger,
    int BookingsSeen,
    int Imported,
    int Updated,
    int Skipped,
    int Failed,
    string? Error)
{
    // Booked sessions: how many bookings were counted, how many sessions changed, and what went wrong.
    public int SessionsSeen { get; init; }
    public int SessionsChanged { get; init; }
    public string? SessionsError { get; init; }

    public TimeSpan? Duration => CompletedAtUtc is DateTime done ? done - StartedAtUtc : null;
}

// Imports party bookings from Just Step Online into the Parties system. Same access rule as the
// rest of Parties: Admin, or a Manager at that location.
public interface IBookingImportService
{
    // The saved setup, or defaults (disabled, no password) when the location has none yet.
    Task<Result<BookingImportSettingsView>> GetSettingsAsync(LocationScope scope, int locationId);

    // Creates or updates the location's setup, encrypting a new password when one is given.
    Task<Result<BookingImportSettingsView>> SaveSettingsAsync(LocationScope scope, BookingImportSettingsInput input, string actingUserId);

    // What to bring in: everything is off until it's switched on. The types are those of the location's
    // upcoming imported parties and any already set to a kind of hire, most used first.
    Task<Result<BookingImportChoicesView>> GetChoicesAsync(LocationScope scope, int locationId);

    // Whether booked sessions come in: the import is on, with sessions among what it brings. An Admin who
    // gives no location is told about any of the company's.
    Task<Result<bool>> AreSessionsOnAsync(LocationScope scope, int? locationId);

    // Parties already imported change at the next import. Switching requests off deletes the ones stored
    // at the location, and switching sessions off hides the ones still to come.
    Task<Result<BookingImportChoicesView>> SaveChoicesAsync(LocationScope scope, BookingImportChoicesInput input, string actingUserId);

    // Signs in with the given username and password (or, when password is null, the stored one) to
    // check the credentials work. Doesn't import anything.
    Task<Result<bool>> TestConnectionAsync(LocationScope scope, int locationId, string username, string? password);

    // Runs the import for a location now (Trigger = Manual), returning the run that was recorded.
    Task<Result<BookingImportRunView>> RunNowAsync(LocationScope scope, int locationId);

    // Counts who was booked into sessions from this day up to where the ordinary import starts, a month at a
    // time. Can take a few minutes. Safe to run again. Totals only, and no parties.
    Task<Result<BookingImportRunView>> BringInPastSessionsAsync(LocationScope scope, int locationId, DateOnly from);

    // The most recent runs for a location, newest first.
    Task<Result<List<BookingImportRunView>>> GetHistoryAsync(LocationScope scope, int locationId, int take = 20);

    // The core import for one location, used by the background sweep and by RunNowAsync. Runs
    // unfiltered (system) and stamps the given company, so callers must pass the real company id.
    Task<BookingImportRunView> RunImportAsync(int companyId, int locationId, BookingImportTrigger trigger, CancellationToken cancellationToken = default);
}
