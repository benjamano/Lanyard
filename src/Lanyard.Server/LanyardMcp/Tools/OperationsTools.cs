using System.ComponentModel;
using Lanyard.Application.Services.Insights;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.DTO.OperationsAlerts;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record AlertInfo(
    Guid Id, string Type, string Severity, string Status, string Title, string? Detail, string? About, string? Location, string Raised, string LastSeen, int TimesSeen,
    string? AcknowledgedBy, string? ResolvedBy, string? Resolved, string? Resolution, string? Note);

public record AlertList(
    [property: Description("Everything you can see, whatever you filtered by. So are the next two.")] int AllOpen,
    int AllAcknowledged, int AllCritical, List<AlertInfo> Alerts);

public record AlertHistory(int Total, List<AlertInfo> Alerts);

public record AlertDone(string Message);

public record WhatsOnEntry(
    Guid PartyId, string Title, string? What, string Start, string End, List<string> Times, int Children, int? Adults, string? Room, bool WholeVenue, string? Host,
    [property: Description("Whether any are recorded. Agents can't read what they are: the person has to look in Lanyard.")] bool AllergiesGiven, string? Menu, bool Provisional, bool Cancelled, string? Payment, decimal? BalanceDue);

public record WhatsOnShift(string Name, string? Position, string Start, string End);

public record WhatsOnDayInfo(string Date, List<WhatsOnEntry> Items, List<WhatsOnShift> Staff, WhatsOnTotals Totals,
    [property: Description("Sessions people book tickets for, such as open play, as totals. Only those booked online: walk-ins aren't counted.")] List<WhatsOnSessionInfo> Sessions);

public record WhatsOnSessionInfo(
    string Name, string Start, string End, int Bookings, int Children,
    [property: Description("Left out when it isn't known.")] int? Adults,
    [property: Description("How many people it holds, children and adults together. Left out when it isn't known.")] int? Places, int? PlacesLeft);

public record WhatsOnInfo(int LocationId, List<WhatsOnDayInfo> Days, WhatsOnTotals Totals, List<string> Warnings);

public record InsightsTotalsInfo(
    int Games, int WalkInGames, int Players, int Parties, int ExpectedChildren, decimal? ClockedHours, decimal? RotaHours, decimal? LabourHoursPerGame, decimal? GamesPerStaffHour,
    [property: Description("People booked online into sessions such as open play. Walk-ins aren't counted, nor the adults of a session where the number isn't known. Left out when it isn't known.")] int? BookedIntoSessions);

public record InsightsDayInfo(string Date, int Games, int Players, int Parties, decimal? ClockedHours, decimal? RotaHours, int? BookedIntoSessions);

public record InsightsHourInfo(string Day, string Hour, decimal AverageGames, decimal AveragePlayers, decimal? AverageStaff, decimal? AverageRotaStaff, string? Flag,
    [property: Description("People booked online into the sessions on in that hour. Left out when it isn't known.")] decimal? AverageBookedIntoSessions);

public record InsightsDaypartInfo(string Name, int Games, int Players, decimal? ClockedHours, decimal? RotaHours);

public record InsightsComparisonInfo(string Measure, string Verdict, string From, string To, int Now, int Before, int? PercentChange);

public record InsightsWeekInfo(string From, string To, decimal Value);

public record InsightsWeeklyInfo(
    decimal Total, [property: Description("The same days before. Left out when it isn't all known.")] decimal? Before,
    [property: Description("Only counted from this day, because it isn't known for the days before. Left out when it covers them all.")] string? CountedFrom, List<InsightsWeekInfo> Weeks,
    [property: Description("Parties with no booking date, or sessions with no takings, that may be missing from the total.")] int NotKnown);

public record InsightsLeadBandInfo(string HowFarAhead, int Parties);

public record InsightsFullTimeInfo(string Day, string Start, int Sessions, decimal PercentBooked);

public record InsightsBookingsInfo(
    [property: Description("Party bookings by the week they were made, not the week of the party.")] InsightsWeeklyInfo? PartyBookingsMade,
    [property: Description("Half of those parties were booked further ahead than this.")] int? UsualDaysAhead, List<InsightsLeadBandInfo>? HowFarAheadPartiesAreBooked,
    [property: Description("Pounds, by the week of the session. Online bookings only, without walk-ins or refunds.")] InsightsWeeklyInfo? OnlineTicketTakings,
    [property: Description("The average share of places booked online at each weekday and time, fullest first.")] List<InsightsFullTimeInfo>? HowFullSessionsWere, string? FullnessKnownFrom);

public record InsightsInfo(
    int LocationId, string Location, string From, string To, InsightsTotalsInfo Totals, InsightsTotalsInfo Before, InsightsComparisonInfo Comparison,
    List<InsightsDayInfo> Days, List<InsightsHourInfo> TypicalWeek, List<InsightsDaypartInfo> Dayparts, string? NoFlagsBecause,
    [property: Description("When parties were booked, what sessions took online and how full they were. A part is left out when there's nothing for it.")] InsightsBookingsInfo? Bookings);

// The Operations alerts page. The service works out who is asking and shows a Manager only their
// own location's.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.OperationsAlerts)]
public class AlertTools(IOperationsAlertService alerts, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_alerts_open", Title = "Open alerts", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Problems that need looking at: offline kiosks, failed automations, missed clock-ins, overdue training, missed checklists and so on. Most serious first.")]
    public async Task<AlertList> OpenAsync(
        [Description("For example KioskOffline.")] string? type = null,
        [Description("Info, Warning or Critical, and anything worse.")] string? minimumSeverity = null,
        [Description("Leave out the ones someone has acknowledged.")] bool notAcknowledgedOnly = false,
        [Description("For an Admin, only one location's.")] int? locationId = null)
    {
        OperationsAlertCounts counts = AgentCaller.Unwrap(await alerts.GetCountsAsync());

        return new AlertList(counts.Open, counts.Acknowledged, counts.Critical,
            [.. AgentCaller.Unwrap(await alerts.GetOpenAsync(await ReadQueryAsync(type, minimumSeverity, locationId, notAcknowledgedOnly))).Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_alerts_history", Title = "Past alerts", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Alerts that have been resolved lately, newest first, and how.")]
    public async Task<AlertHistory> HistoryAsync(
        string? type = null,
        [Description("Info, Warning or Critical, and anything worse.")] string? minimumSeverity = null,
        [Description("For an Admin, only one location's.")] int? locationId = null,
        [Description("From 1.")] int page = 1,
        [Description("How many on a page, up to 100.")] int limit = 25)
    {
        // The service counts pages from 0.
        OperationsAlertHistoryPage found = AgentCaller.Unwrap(await alerts.GetHistoryAsync(
            await ReadQueryAsync(type, minimumSeverity, locationId, false), Math.Max(page, 1) - 1, Math.Clamp(limit, 1, 100)));

        return new AlertHistory(found.TotalCount, [.. found.Alerts.Select(Describe)]);
    }

    [McpServerTool(Name = "lanyard_alerts_acknowledge", Title = "Acknowledge an alert", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Shows the other managers that you're dealing with an alert. It stays open.")]
    public async Task<AlertDone> AcknowledgeAsync(Guid alertId)
    {
        AgentCaller.Unwrap(await alerts.AcknowledgeAsync(alertId));

        return new AlertDone("Acknowledged.");
    }

    [McpServerTool(Name = "lanyard_alerts_resolve", Title = "Resolve an alert", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Closes an alert as sorted. This doesn't fix what caused it, and it may be raised again if it's still going on.")]
    public async Task<AlertDone> ResolveAsync(Guid alertId, [Description("What was done, for the history.")] string? note = null)
    {
        AgentCaller.Unwrap(await alerts.ResolveAsync(alertId, note));

        return new AlertDone("Resolved.");
    }

    private async Task<OperationsAlertQuery> ReadQueryAsync(string? type, string? minimumSeverity, int? locationId, bool onlyUnacknowledged) => new(
        type is null ? null : AgentCaller.ParseEnum<OperationsAlertType>(type, nameof(type)),
        minimumSeverity is null ? null : AgentCaller.ParseEnum<OperationsAlertSeverity>(minimumSeverity, nameof(minimumSeverity)),
        locationId is int location ? await caller.ResolveLocationAsync(location) : null,
        onlyUnacknowledged);

    private static AlertInfo Describe(OperationsAlertView x) => new(
        x.Id, x.Type.ToString(), x.Severity.ToString(), x.Status.ToString(), x.Title, x.Detail, x.SubjectName, x.LocationName,
        AgentText.DateAndTime(x.RaisedAtUtc), AgentText.DateAndTime(x.LastSeenAtUtc), x.OccurrenceCount, x.AcknowledgedByName,
        x.ResolvedByName, AgentText.DateAndTime(x.ResolvedAtUtc), x.Resolution?.ToString(), x.ResolutionNote);
}

// The What's on page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Parties)]
public class WhatsOnTools(IWhatsOnService whatsOn, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_whats_on", Title = "What's on", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Everything booked at a location day by day, with who is working and the totals to plan for: children, food and money still owed. Booked sessions are listed apart from parties. Up to 62 days.")]
    public async Task<WhatsOnInfo> GetAsync(
        [Description("First day, yyyy-MM-dd.")] string from,
        [Description("Last day, yyyy-MM-dd. Leave out for just the first day.")] string? to = null,
        bool includeCancelled = false,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        DateOnly first = AgentCaller.ParseDate(from, nameof(from));
        DateOnly last = to is null ? first : AgentCaller.ParseDate(to, nameof(to));

        WhatsOnRange range = AgentCaller.Unwrap(await whatsOn.GetRangeAsync(
            await caller.GetScopeAsync(), await caller.ResolveLocationAsync(locationId), first, last, includeCancelled));

        return new WhatsOnInfo(range.LocationId, [.. range.Days.Select(Describe)], range.Totals, range.Warnings);
    }

    private static WhatsOnDayInfo Describe(WhatsOnDay day) => new(AgentText.Date(day.Date),
        [.. day.Items.Select(x => new WhatsOnEntry(
            x.Id, x.Title, x.Subtitle, AgentText.DateAndTime(x.StartUtc), AgentText.DateAndTime(x.EndUtc),
            [.. x.Markers.Select(m => $"{m.Label} {RotaTime.LocalTime(m.AtUtc):HH:mm}")], x.Children, x.Adults, x.Room, x.TakesWholeVenue, x.HostName, x.AllergyNotes is not null,
            x.MenuType?.ToString(), x.IsProvisional, x.IsCancelled, x.PaymentStatus?.ToString(), x.BalanceDue))],
        [.. day.Staff.Select(x => new WhatsOnShift(x.Name, x.Position, AgentText.DateAndTime(x.StartUtc), AgentText.DateAndTime(x.EndUtc)))],
        day.Totals,
        [.. day.Sessions.Select(x => new WhatsOnSessionInfo(x.Name, AgentText.DateAndTime(x.StartUtc), AgentText.DateAndTime(x.EndUtc), x.Bookings, x.Children, x.Adults, x.Places, x.PlacesLeft))]);
}

// The Insights page.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Insights)]
public class InsightsTools(IDemandInsightsService insights, AgentCaller caller, AgentLookups lookups, TimeProvider timeProvider)
{
    [McpServerTool(Name = "lanyard_insights_report", Title = "Demand and staffing", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How busy a location was against how many staff were in, compared with the same number of days before: totals, each day, and a typical week hour by hour with the hours that had too few or too many staff. Also party bookings made each week and how far ahead, online ticket takings, and how full sessions were. Up to 93 days.")]
    public async Task<InsightsInfo> ReportAsync(
        [Description("First day, yyyy-MM-dd. Leave out for the last 28 days.")] string? from = null,
        [Description("Last day, yyyy-MM-dd. Leave out for yesterday.")] string? to = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        InsightsReport report = AgentCaller.Unwrap(await insights.GetReportAsync(await caller.GetScopeAsync(), await ReadQueryAsync(from, to, locationId)));
        InsightsSummary summary = report.Summary;
        InsightsFigures figures = summary.Figures;

        // As on the page: no staff figures without scheduling.
        bool staffing = await lookups.IsFeatureOnAsync(CompanyFeature.StaffScheduling);
        bool sessions = summary.HasSessionData;

        return new InsightsInfo(
            summary.LocationId, summary.LocationName, AgentText.Date(summary.From), AgentText.Date(summary.To),
            Describe(figures.Totals, staffing, sessions), Describe(report.Previous.Totals, staffing, report.HasSessionsBefore),
            new InsightsComparisonInfo(report.Comparison.Measure.ToString(), report.Comparison.Verdict.ToString(),
                AgentText.Date(report.Comparison.PreviousFrom), AgentText.Date(report.Comparison.PreviousTo), report.Comparison.Now, report.Comparison.Before, report.Comparison.PercentChange),
            [.. figures.Days.Select(x => new InsightsDayInfo(
                AgentText.Date(x.Date), x.Games, x.Players, x.Parties, If(staffing, x.ClockedHours), If(staffing, x.RotaHours), x.BookedPeople))],
            [.. figures.Cells.Where(x => x.Samples > 0 && (x.Games > 0 || x.Players > 0 || x.ClockedHours > 0 || x.RotaHours > 0 || x.BookedPeople > 0)).Select(x => new InsightsHourInfo(
                x.Day.ToString(), $"{x.Hour:00}:00", Math.Round(x.AverageGames, 1), Math.Round(x.AveragePlayers, 1),
                If(staffing, x.AverageStaff), If(staffing, x.AverageRotaStaff),
                staffing && x.Flag is StaffingFlag.Understaffed or StaffingFlag.Overstaffed or StaffingFlag.NoClockIns ? x.Flag.ToString() : null,
                x.BookedSamples > 0 ? Math.Round(x.AverageBookedPeople, 1) : null))],
            [.. figures.Dayparts.Select(x => new InsightsDaypartInfo(x.Name, x.Games, x.Players, If(staffing, x.ClockedHours), If(staffing, x.RotaHours)))],
            staffing && !figures.FlagsAvailable ? figures.FlagsUnavailableReason : null,
            report.Bookings is { HasAny: true } bookings ? Describe(bookings) : null);
    }

    private static InsightsBookingsInfo Describe(InsightsBookings bookings) => new(
        Describe(bookings.PartiesMade), bookings.LeadTimes?.MedianDays, bookings.LeadTimes?.Bands.ConvertAll(x => new InsightsLeadBandInfo(x.Label, x.Parties)),
        Describe(bookings.Takings), bookings.Fullness?.Times.ConvertAll(x => new InsightsFullTimeInfo(x.Day.ToString(), $"{x.Start:HH:mm}", x.Sessions, Math.Round(x.Percent, 1))),
        bookings.Fullness?.Since is DateOnly since ? AgentText.Date(since) : null);

    private static InsightsWeeklyInfo? Describe(InsightsWeekly? weekly) => weekly is null ? null : new(
        weekly.Total, weekly.Before, weekly.Since is DateOnly since ? AgentText.Date(since) : null,
        weekly.Weeks.ConvertAll(x => new InsightsWeekInfo(AgentText.Date(x.From), AgentText.Date(x.To), x.Value)), weekly.Unknown);

    [McpServerTool(Name = "lanyard_insights_export", Title = "Export insights as CSV", ReadOnly = true, OpenWorld = false)]
    [Description("The demand and staffing figures as a CSV with a row for every hour of every day. When parties were booked, ticket takings and how full sessions were aren't in it. Counts and hours only, no names. Up to 93 days.")]
    public async Task<List<ContentBlock>> ExportAsync(
        [Description("First day, yyyy-MM-dd. Leave out for the last 28 days.")] string? from = null,
        [Description("Last day, yyyy-MM-dd. Leave out for yesterday.")] string? to = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        InsightsExportFile file = AgentCaller.Unwrap(await insights.ExportCsvAsync(await caller.GetScopeAsync(), await ReadQueryAsync(from, to, locationId)));

        return AgentFile.From(file.FileName, file.ContentType, file.Content);
    }

    private async Task<InsightsQuery> ReadQueryAsync(string? from, string? to, int? locationId)
    {
        DateOnly last = to is null ? RotaTime.LocalDate(timeProvider.GetUtcNow().UtcDateTime).AddDays(-1) : AgentCaller.ParseDate(to, nameof(to));
        DateOnly first = from is null ? last.AddDays(1 - InsightsQuery.DefaultRangeDays) : AgentCaller.ParseDate(from, nameof(from));

        return new InsightsQuery(await caller.ResolveLocationAsync(locationId), first, last);
    }

    private static decimal? If(bool shown, decimal? value) => shown && value is decimal number ? Math.Round(number, 1) : null;

    private static InsightsTotalsInfo Describe(InsightsTotals x, bool staffing, bool sessions) => new(
        x.Games, x.WalkInGames, x.Players, x.Parties, x.ExpectedChildren,
        If(staffing, x.ClockedHours), If(staffing, x.RotaHours), If(staffing, x.LabourHoursPerGame), If(staffing, x.GamesPerStaffHour), sessions ? x.BookedPeople : null);
}
