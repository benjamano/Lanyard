using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.BookingImport;

// Talks to Just Step Online: signs in with a location's credentials and reads its booking report.
// Nothing here touches the database - it just fetches and parses, returning a Result the caller
// turns into bookings. A sign-in failure is a plain Result.Fail, not an exception.
public interface IJustStepClient
{
    // Signs in and returns the bookings between the two dates (inclusive). On a bad login or an
    // unreadable page, Result.Fail with a short reason; LoginFailed is distinguished so the caller
    // can record it separately. withEmails reads a second report for the contacts' emails; the bookings
    // still come back, without emails, when that one can't be read.
    Task<Result<IReadOnlyList<ExternalBookingDto>>> FetchBookingsAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, bool withEmails, CancellationToken cancellationToken = default);

    // When each party between the two dates (inclusive) was booked, by reference, in venue time.
    Task<Result<IReadOnlyDictionary<string, DateTime>>> FetchBookedDatesAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, CancellationToken cancellationToken = default);

    // Who is booked into sessions between the two dates (inclusive), as totals only, and how many places
    // there are on each of placesDays that could be read (Just Step has none for days that have passed).
    Task<Result<ExternalSessionsDto>> FetchSessionsAsync(
        JustStepVisit visit, DateOnly from, DateOnly to, IReadOnlyCollection<DateOnly> placesDays, CancellationToken cancellationToken = default);

    // Signs in only, for the "Test connection" button. Ok(true) when the credentials work.
    Task<Result<bool>> TestLoginAsync(string username, string password, CancellationToken cancellationToken = default);
}
