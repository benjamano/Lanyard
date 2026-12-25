using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Infrastructure.DTO.Scheduling;

// One unmet contract requirement for one person in one Monday-starting week.
public record ContractWarning(string UserId, DateOnly WeekStart, ContractWarningKind Kind, string Message);

// One line of the rota grid. Shifts are this location's only (including removed-but-not-yet-told
// ones, for the manager's benefit); HoursByWeek counts active shifts at every location in the
// company, because a contract is with the company, not a site.
public record RotaStaffRow(
    UserProfile User,
    UserPosition? PrimaryPosition,
    List<Shift> Shifts,
    Dictionary<DateOnly, decimal> HoursByWeek,
    List<ContractWarning> Warnings,
    bool IsLocationMember)
{
    public string DisplayName => RotaNames.For(User);

    // Pending and approved time off overlapping the range, with its type, shown beside the shifts.
    public List<TimeOffRequest> TimeOff { get; init; } = [];

    public TimeOffRequest? TimeOffOn(DateOnly day) => TimeOff.FirstOrDefault(x => x.Covers(day));

    // Under 18 (or under school leaving age) at some point in the range, so the young worker limits
    // apply - shown as a chip by their name. Never the dates themselves.
    public bool IsYoungWorker { get; init; }

    // Their weekly availability (StaffAvailability), shown beside the shifts.
    public List<StaffAvailability> Availability { get; init; } = [];

    // The times they've said they can't work that start on this day.
    public List<StaffAvailability> UnavailableOn(DateOnly day) =>
        Availability.Where(x => x.Kind == AvailabilityKind.Unavailable && StaffAvailabilityRules.AppliesOn(x, day)).OrderBy(x => x.StartTime).ToList();
}

public record RotaRangeView(
    int LocationId,
    int CompanyId,
    string LocationName,
    DateOnly From,
    DateOnly To,
    List<RotaStaffRow> Rows,
    List<StaffPosition> Positions,
    int UnpublishedChangeCount,
    int PeopleWithUnpublishedChanges)
{
    // Shifts in the range with nobody on them yet (including open drafts).
    public List<Shift> OpenShifts { get; init; } = [];

    // How many people have asked for each open shift and are waiting for an answer, keyed by shift
    // id. Only shifts somebody has asked for are present.
    public Dictionary<Guid, int> OpenShiftRequests { get; init; } = [];

    // Of UnpublishedChangeCount, how many are open shifts (they affect no one person).
    public int UnpublishedOpenShiftCount { get; init; }

    // Required training the person on each upcoming shift isn't current on by its start, keyed by
    // shift id. Only shifts with a gap are present.
    public Dictionary<Guid, List<TrainingGap>> TrainingGapsByShift { get; init; } = [];

    public IReadOnlyList<TrainingGap> TrainingGapsFor(Shift shift) =>
        TrainingGapsByShift.TryGetValue(shift.Id, out List<TrainingGap>? gaps) ? gaps : [];

    // The location's school holidays, bank holidays and closed days touching the range.
    public List<RotaHoliday> Holidays { get; init; } = [];

    public RotaHolidayDay HolidayOn(DateOnly day) => RotaHolidayRules.For(Holidays, day);
}

public record ShiftSaveResult(Shift Shift, List<string> Warnings);

public record PublishedChange(string UserId, List<Shift> New, List<Shift> Changed, List<Shift> Removed);

public record PublishResult(List<PublishedChange> Changes)
{
    // Open shifts published (new or changed) by this publish, announced to everyone who could work them.
    public List<Shift> OpenedShifts { get; init; } = [];

    // Of the upcoming shifts just published (new or changed), how many are for someone missing
    // the position's required training. Publishing goes ahead; the manager is warned.
    public int ShiftsMissingTraining { get; init; }

    public int PeopleAffected => Changes.Count;
    public int ShiftCount => Changes.Sum(x => x.New.Count + x.Changed.Count + x.Removed.Count) + OpenedShifts.Count;
}

public record CopyRangeResult(int Copied, List<string> Skipped);

public record ShiftReminderDue(Shift Shift, bool SendEmail);

public static class RotaNames
{
    public static string For(UserProfile? user)
    {
        if (user is null)
        {
            return "Unknown";
        }

        string name = user.GetName().Trim();

        return string.IsNullOrWhiteSpace(name) ? user.UserName ?? "Unknown" : name;
    }

    // For screens anyone can see (the clock-in terminal): "Amy C.", enough to find yourself
    // and to tell two Amys apart, without a full name. Never falls back to an email address.
    public static string Public(UserProfile? user)
    {
        string first = user?.FirstName?.Trim() ?? string.Empty;
        string last = user?.LastName?.Trim() ?? string.Empty;

        if (first.Length == 0)
        {
            return user?.UserName ?? "Unknown";
        }

        return last.Length == 0 ? first : $"{first} {last[0]}.";
    }
}

// The one place rota numbers are formatted, shared by contract-warning messages (service layer)
// and the grid/My Shifts (UI) so the two can't drift apart.
public static class RotaFormat
{
    public static readonly System.Globalization.CultureInfo Uk = System.Globalization.CultureInfo.GetCultureInfo("en-GB");

    public static string Hours(decimal hours) => $"{hours.ToString("0.##", Uk)} h";

    // "09:00–17:00", with "(+1)" when it runs past midnight - in venue-local time.
    public static string TimeRange(DateTime startUtc, DateTime endUtc)
    {
        bool nextDay = Enum.RotaTime.LocalDate(endUtc) > Enum.RotaTime.LocalDate(startUtc);

        return $"{Enum.RotaTime.LocalTime(startUtc).ToString("HH:mm", Uk)}–{Enum.RotaTime.LocalTime(endUtc).ToString("HH:mm", Uk)}{(nextDay ? " (+1)" : string.Empty)}";
    }

    public static string LocalTime(DateTime utc) => Enum.RotaTime.LocalTime(utc).ToString("HH:mm", Uk);

    public static string DayAndTime(DateTime utc) => Enum.RotaTime.ToVenueLocal(utc).ToString("ddd d MMM 'at' HH:mm", Uk);
}
