namespace Lanyard.Infrastructure.Enum;

// Stored as a number, so don't renumber.
public enum OpeningHoursWeek
{
    // Term time, and holidays too at a location with no holiday week.
    Usual = 0,

    // School and bank holidays.
    Holiday = 1
}
