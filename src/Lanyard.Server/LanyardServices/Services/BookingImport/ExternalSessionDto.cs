namespace Lanyard.Application.Services.BookingImport;

// One session as counted from Just Step Online, in venue-local time. Totals only: the people behind them
// are added up while the reports are read and go no further.
public sealed record ExternalSessionDto(string Name, DateOnly Date, TimeOnly Start, TimeOnly End, int Bookings, int Children, int? Adults, int? Places, decimal? Takings);

// PlacesDays are the days whose places were read, so a session missing on one of them isn't on sale.
// Unread is how many bookings had no session time that could be read.
public sealed record ExternalSessionsDto(IReadOnlyList<ExternalSessionDto> Sessions, IReadOnlyList<DateOnly> PlacesDays, int Unread);

// One sign-in, shared by everything one run reads. Never shared between locations.
public sealed class JustStepVisit(string username, string password)
{
    public string Username { get; } = username;
    public string Password { get; } = password;
    public bool SignedIn { get; set; }

    internal Dictionary<string, string> Cookies { get; } = [];
}
