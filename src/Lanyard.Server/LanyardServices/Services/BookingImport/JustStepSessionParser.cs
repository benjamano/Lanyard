using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.BookingImport;

// Reads who is booked into sessions from Just Step Online's pages and adds them up. No page has it all:
// the ticket report has each booking's day, event and children, the daily report has the adults but only
// dates its first day, and the booking desk has how many places there are.
//
// A session's name only ever comes from the venue's own list of events. The booking's own cell can end
// in something the customer typed.
public static partial class JustStepSessionParser
{
    // For an event that has gone from the venue's list.
    public const string UnlistedEvent = "Other session";

    private const string EventPrefix = "Ticket Selling-";

    // Columns, in order, of a booking on the ticket report.
    private const int ColRef = 0;
    private const int ColTime = 1;
    private const int ColTel = 3;
    private const int ColEvent = 4;       // "/ School Days (Mon to Fri)"
    private const int ColChildren = 5;
    private const int ColPaid = 8;
    private const int ColBookType = 10;
    private const int MinCells = 11;

    private static readonly string[] Headings =
    [
        "eventref", "eventtime", "contact", "telno", "eventtypecomments", "noofchildren",
        "totaldue", "discount", "paid", "balancedue", "booktype"
    ];

    // The phone number is only here to find the same booking on the daily report. Neither leaves this folder.
    internal sealed record Ticket(string Ref, DateOnly Date, TimeOnly? Start, TimeOnly? End, string Event, string Phone, int Children, decimal? Paid)
    {
        private bool PrintMembers(StringBuilder builder)
        {
            builder.Append(nameof(Ref)).Append(" = ").Append(Ref);
            return true;
        }
    }

    internal sealed record DailyRow(TimeOnly? Start, TimeOnly? End, string Phone, int Children, int Adults)
    {
        private bool PrintMembers(StringBuilder builder)
        {
            builder.Append(nameof(Start)).Append(" = ").Append(Start);
            return true;
        }
    }

    internal sealed record DeskSlot(string Event, TimeOnly Start, TimeOnly End, int Places);

    // The events in the ticket report's own filter.
    internal static IReadOnlyList<string> ParseEvents(string reportPage) =>
        [.. new HtmlParser().ParseDocument(reportPage).QuerySelectorAll("option")
            .Select(x => JustStepReportParser.Collapse(x.TextContent))
            .Where(x => x.StartsWith(EventPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(x => Shorten(x[EventPrefix.Length..].Trim()))
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    // Null when the report isn't laid out as expected, as for parties: a day that wasn't read would look
    // like nobody was booked.
    internal static IReadOnlyList<Ticket>? ParseTickets(string html, IReadOnlyList<string> events)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        Dictionary<string, Ticket> tickets = [];
        DateOnly? day = null;
        bool headingsSeen = false;
        bool dayHasBooking = false;

        foreach (List<string> cells in Rows(html))
        {
            if (cells.Count >= MinCells && Headings.SequenceEqual(cells.Take(MinCells).Select(JustStepReportParser.LettersOnly)))
            {
                headingsSeen = true;
                continue;
            }

            string joined = JustStepReportParser.Collapse(string.Join(" ", cells));
            Match header = JustStepReportParser.DayHeader().Match(joined);

            if (header.Success)
            {
                if (day is not null)
                {
                    return null;
                }

                day = JustStepReportParser.ParseUkDate(header.Groups["date"].Value);
                dayHasBooking = false;
                continue;
            }

            if (JustStepReportParser.DayTotals().IsMatch(joined))
            {
                if (!dayHasBooking)
                {
                    return null;
                }

                day = null;
                continue;
            }

            if (cells.Count < MinCells)
            {
                continue;
            }

            if (day is null || !JustStepReportParser.AllDigits().IsMatch(cells[ColRef]))
            {
                return null;
            }

            dayHasBooking = true;

            if (cells[ColBookType].Contains("cancel", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (TimeOnly? start, TimeOnly? end) = JustStepReportParser.ParseTimes(cells[ColTime]);
            tickets[cells[ColRef]] = new Ticket(cells[ColRef], day.Value, start, end, EventIn(cells[ColEvent], events) ?? UnlistedEvent,
                Digits(cells[ColTel]), JustStepReportParser.ParseInt(cells[ColChildren]), JustStepReportParser.ParseMoney(cells[ColPaid]));
        }

        return headingsSeen && day is null ? [.. tickets.Values] : null;
    }

    internal static IReadOnlyList<DailyRow>? ParseDaily(string html)
    {
        List<DailyRow> bookings = [];
        (int Phone, int Adults, int Children)? columns = null;

        foreach (List<string> cells in Rows(html))
        {
            List<string> names = [.. cells.Select(JustStepReportParser.LettersOnly)];

            if (names.Contains("adults") && names.Contains("children") && names.Contains("telephone"))
            {
                columns = (names.IndexOf("telephone"), names.IndexOf("adults"), names.IndexOf("children"));
                continue;
            }

            if (columns is not var (phone, adults, children) || cells.Count <= Math.Max(phone, Math.Max(adults, children)))
            {
                continue;
            }

            (TimeOnly? start, TimeOnly? end) = JustStepReportParser.ParseTimes(cells[0]);
            bookings.Add(new DailyRow(start, end, Digits(cells[phone]), JustStepReportParser.ParseInt(cells[children]), JustStepReportParser.ParseInt(cells[adults])));
        }

        return columns is null ? null : bookings;
    }

    // How many adults came with each ticket, by reference. One is left out when the daily report has no
    // such booking, or has several that could be it with different numbers.
    internal static Dictionary<string, int> MatchAdults(IEnumerable<Ticket> tickets, IEnumerable<DailyRow> daily)
    {
        var rows = daily.ToLookup(x => (x.Start, x.End, x.Phone, x.Children), x => x.Adults);
        Dictionary<string, int> adults = [];

        foreach (var same in tickets.GroupBy(x => (x.Start, x.End, x.Phone, x.Children)))
        {
            List<int> found = [.. rows[same.Key]];
            bool oneSession = found.Count == same.Count() && same.Select(x => (x.Date, x.Event)).Distinct().Count() == 1;

            if (found.Count == 0 || (found.Distinct().Count() > 1 && !oneSession))
            {
                continue;
            }

            foreach ((Ticket ticket, int index) in same.Select((x, i) => (x, i)))
            {
                adults[ticket.Ref] = found[Math.Min(index, found.Count - 1)];
            }
        }

        return adults;
    }

    // The booking desks on the first page after signing in. One is for parties and one for tickets.
    internal static IReadOnlyList<string> ParseDeskPaths(string homePage, Uri site) =>
        [.. new HtmlParser().ParseDocument(homePage).QuerySelectorAll("a[href]")
            .Select(x => Uri.TryCreate(site, x.GetAttribute("href"), out Uri? link) && link.Host == site.Host ? link.AbsolutePath.TrimEnd('/') : string.Empty)
            .Where(x => DeskPath().IsMatch(x))
            .Distinct()];

    // The sessions on sale on one day. Null when the answer couldn't be read.
    internal static IReadOnlyList<DeskSlot>? ParseDesk(string json, IReadOnlyList<string> events)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("ok", out JsonElement ok) || ok.ValueKind != JsonValueKind.True
                || !document.RootElement.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            List<DeskSlot> slots = [];

            foreach (JsonElement item in items.EnumerateArray())
            {
                // An event that isn't on sale that day has no data.
                if (EventIn(Text(item, "name"), events) is not string name
                    || !item.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("time_slots", out JsonElement times) || times.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement slot in times.EnumerateArray())
                {
                    if (JustStepReportParser.ParseTimes($"{Text(slot, "start_time")} - {Text(slot, "end_time")}") is (TimeOnly start, TimeOnly end)
                        && slot.TryGetProperty("max_bookings_allowed", out JsonElement most) && most.ValueKind == JsonValueKind.Number && most.TryGetInt32(out int places) && places > 0)
                    {
                        slots.Add(new DeskSlot(name, start, end, places));
                    }
                }
            }

            return slots;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // Adds the bookings up by session, and puts each session's places beside it. One on sale that nobody
    // has booked yet counts as a session too, or an average of how full they were would leave it out.
    internal static ExternalSessionsDto Count(IReadOnlyList<Ticket> tickets, IReadOnlyDictionary<string, int> adults, IReadOnlyDictionary<DateOnly, IReadOnlyList<DeskSlot>> desk)
    {
        List<Ticket> timed = [.. tickets.Where(x => x.Start is not null && x.End is not null)];
        List<ExternalSessionDto> sessions = [.. timed
            .GroupBy(x => (x.Event, x.Date, Start: x.Start!.Value, End: x.End!.Value))
            .Select(g => new ExternalSessionDto(g.Key.Event, g.Key.Date, g.Key.Start, g.Key.End, g.Count(), g.Sum(x => x.Children),
                g.All(x => adults.ContainsKey(x.Ref)) ? g.Sum(x => adults[x.Ref]) : null, null,
                g.All(x => x.Paid is not null) ? g.Sum(x => x.Paid) : null))];

        foreach ((DateOnly day, IReadOnlyList<DeskSlot> slots) in desk)
        {
            foreach (DeskSlot slot in slots)
            {
                int index = sessions.FindIndex(x => x.Date == day && x.Start == slot.Start && x.End == slot.End && x.Name == slot.Event);

                // The bookings may name an event that has since been renamed or taken off the list.
                if (index < 0 && slots.Count(x => x.Start == slot.Start && x.End == slot.End) == 1)
                {
                    index = sessions.FindIndex(x => x.Date == day && x.Start == slot.Start && x.End == slot.End && x.Name == UnlistedEvent);
                }

                if (index < 0)
                {
                    sessions.Add(new ExternalSessionDto(slot.Event, day, slot.Start, slot.End, 0, 0, 0, slot.Places, 0));
                }
                else
                {
                    sessions[index] = sessions[index] with { Places = slot.Places };
                }
            }
        }

        return new ExternalSessionsDto(sessions, [.. desk.Keys], tickets.Count - timed.Count);
    }

    // The listed event a cell starts with, as the list writes it. The longest wins, as one name can be the start of another.
    private static string? EventIn(string cell, IReadOnlyList<string> events)
    {
        string text = JustStepReportParser.Collapse(cell).TrimStart('/', ' ');

        return events
            .Where(x => text.StartsWith(x, StringComparison.OrdinalIgnoreCase) && (text.Length == x.Length || !char.IsLetterOrDigit(text[x.Length])))
            .MaxBy(x => x.Length);
    }

    private static IEnumerable<List<string>> Rows(string html) =>
        new HtmlParser().ParseDocument(html).QuerySelectorAll("tr")
            .Select(row => row.Children.Where(c => c.LocalName is "td" or "th").Select(c => JustStepReportParser.Collapse(c.TextContent)).ToList())
            .Where(cells => cells.Count > 0);

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    private static string Shorten(string value) => value.Length <= BookedSession.NameMaxLength ? value : value[..BookedSession.NameMaxLength];

    [GeneratedRegex(@"^/admin/desk/[^/]+$")]
    private static partial Regex DeskPath();
}
