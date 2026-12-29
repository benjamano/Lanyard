using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.BookingImport;

// Turns a Just Step Online "Report" (report_type=2) HTML table into bookings. Pure and static so it
// can be unit-tested against a saved page with no network.
//
// The report is grouped by day: a header row carries just "Friday 02-01-2026", then that day's
// booking rows follow until the next header. A booking row has twelve cells and an all-digits first
// cell (the party ref). "Totals for ..." rows are ignored. A day's extras (food) come after its totals:
// a row with the party ref, the time and a table of what was ordered.
public static partial class JustStepReportParser
{
    // Columns, in order, of a booking row.
    private const int ColRef = 0;
    private const int ColTime = 1;        // "Adventure Play Party 11:30AM - 01:30PM"
    private const int ColContact = 2;
    private const int ColTel = 3;
    private const int ColChild = 4;       // "Lewis Kelley,2016-01-02,Boy"
    private const int ColType = 5;        // "Party Type / Comments"
    private const int ColQty = 6;
    private const int ColTotalDue = 7;
    private const int ColPaid = 9;
    private const int ColBalance = 10;
    private const int ColBookType = 11;

    private const int MinCells = 12;

    // Columns of an extras line.
    private const int ExtraTitle = 0;
    private const int ExtraQty = 1;
    private const int ExtraOptions = 2;   // "Hot Food~!Cold Food~!"
    private const int ExtraRequest = 3;   // typed by the customer
    private const int ExtraCells = 4;
    private const int ExtrasRowCells = 3;

    // The headings those columns have, as letters only so spacing and punctuation don't matter.
    private static readonly string[] Headings =
    [
        "partyref", "partytime", "contact", "telno", "childname", "partytypecomments",
        "noofchildren", "totaldue", "discount", "paid", "balancedue", "booktype"
    ];

    // Null means the report isn't laid out as expected, which isn't the same as a report with no
    // bookings: the import cancels parties that are missing from a report, so it must not act on this.
    public static IReadOnlyList<ExternalBookingDto>? Parse(string html)
    {
        List<ExternalBookingDto> bookings = [];

        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        AngleSharp.Dom.IDocument document = new HtmlParser().ParseDocument(html);

        DateOnly? currentDate = null;
        bool headingsSeen = false;
        bool dayHasBooking = false;

        // The table of extras is inside its party's row, so its lines come straight after that row.
        string? extrasRef = null;
        Dictionary<string, List<List<string>>> extras = [];

        foreach (AngleSharp.Dom.IElement row in document.QuerySelectorAll("tr"))
        {
            // Only the row's own cells. Party food is a table inside a row, and counting its cells too would
            // make that row look as wide as a booking.
            List<string> cells = [.. row.Children.Where(c => c.LocalName is "td" or "th").Select(c => Collapse(c.TextContent))];

            if (cells.Count == 0)
            {
                continue;
            }

            if (cells.Count == ExtraCells)
            {
                if (extrasRef is not null)
                {
                    extras[extrasRef].Add(cells);
                }

                continue;
            }

            extrasRef = cells.Count == ExtrasRowCells && AllDigits().IsMatch(cells[ColRef]) ? cells[ColRef] : null;

            if (extrasRef is not null)
            {
                extras.TryAdd(extrasRef, []);
                continue;
            }

            if (cells.Count >= MinCells && Headings.SequenceEqual(cells.Take(MinCells).Select(LettersOnly)))
            {
                headingsSeen = true;
                continue;
            }

            string joined = Collapse(string.Join(" ", cells));

            // A day header: "Friday 02-01-2026" on its own. "Totals for Friday 02-01-2026 510 ..."
            // carries extra text and so doesn't match.
            Match header = DayHeader().Match(joined);
            if (header.Success)
            {
                // The day before never reached its totals.
                if (currentDate is not null)
                {
                    return null;
                }

                currentDate = ParseUkDate(header.Groups["date"].Value);
                dayHasBooking = false;
                continue;
            }

            // A day ends at its totals, so a booking after them without a new day heading has no date.
            // A day is only listed when it has bookings, so one without any wasn't read properly.
            if (DayTotals().IsMatch(joined))
            {
                if (!dayHasBooking)
                {
                    return null;
                }

                currentDate = null;
                continue;
            }

            if (cells.Count < MinCells)
            {
                continue;
            }

            // As wide as a booking, but with no reference or day we can read. Leaving it out would
            // cancel that party.
            if (currentDate is null || !AllDigits().IsMatch(cells[ColRef]))
            {
                return null;
            }

            dayHasBooking = true;

            (TimeOnly? start, TimeOnly? end) = ParseTimes(cells[ColTime]);
            (string childName, DateOnly? dob) = ParseChild(cells[ColChild]);

            string partyType = !string.IsNullOrWhiteSpace(cells[ColType]) ? cells[ColType] : cells[ColTime];

            bookings.Add(new ExternalBookingDto(
                Ref: cells[ColRef],
                PartyDate: currentDate.Value,
                StartTime: start,
                EndTime: end,
                PartyType: partyType.Trim(),
                ContactName: cells[ColContact].Trim(),
                ContactPhone: cells[ColTel].Trim(),
                ChildName: childName,
                ChildDob: dob,
                Quantity: ParseInt(cells[ColQty]),
                TotalDue: ParseMoney(cells[ColTotalDue]),
                Paid: ParseMoney(cells[ColPaid]),
                Balance: ParseMoney(cells[ColBalance]),
                IsProvisional: cells[ColBookType].Contains("Provision", StringComparison.OrdinalIgnoreCase)));
        }

        // A day still open means the report stopped partway.
        if (!headingsSeen || currentDate is not null)
        {
            return null;
        }

        return [.. bookings.Select(x => extras.TryGetValue(x.Ref, out List<List<string>>? lines) ? x with { Food = ParseFood(lines), Request = ParseRequest(lines) } : x)];
    }

    // The email for each party ref, from the report that has them (report_type=3). Empty when that report
    // isn't laid out as expected: nothing is lost by leaving emails out.
    public static IReadOnlyDictionary<string, string> ParseEmails(string html)
    {
        Dictionary<string, string> emails = [];
        int column = -1;

        foreach (AngleSharp.Dom.IElement row in new HtmlParser().ParseDocument(html).QuerySelectorAll("tr"))
        {
            List<string> cells = [.. row.Children.Where(c => c.LocalName is "td" or "th").Select(c => Collapse(c.TextContent))];

            if (column < 0)
            {
                column = cells.Count > 0 && LettersOnly(cells[ColRef]) == "partyref" ? cells.FindIndex(c => LettersOnly(c) == "telnoemail") : -1;
                continue;
            }

            if (cells.Count > column && AllDigits().IsMatch(cells[ColRef]) && Email().Match(cells[column]) is { Success: true } email
                && MailAddress.TryCreate(email.Value, out _))
            {
                emails[cells[ColRef]] = email.Value;
            }
        }

        return emails;
    }

    // When each party ref was booked, in venue time, from the report that says (report_type=5). Null when that
    // report isn't laid out as expected, or writes the dates some other way.
    public static IReadOnlyDictionary<string, DateTime>? ParseBookedDates(string html)
    {
        Dictionary<string, DateTime> booked = [];
        int column = -1;
        bool unreadable = false;

        foreach (AngleSharp.Dom.IElement row in new HtmlParser().ParseDocument(html).QuerySelectorAll("tr"))
        {
            List<string> cells = [.. row.Children.Where(c => c.LocalName is "td" or "th").Select(c => Collapse(c.TextContent))];

            if (column < 0)
            {
                column = cells.Count > 0 && LettersOnly(cells[ColRef]) == "partyref" ? cells.FindIndex(c => LettersOnly(c) == "bookeddate") : -1;
                continue;
            }

            if (cells.Count <= column || !AllDigits().IsMatch(cells[ColRef]))
            {
                continue;
            }

            if (DateTime.TryParseExact(cells[column], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime at))
            {
                booked[cells[ColRef]] = at;
            }
            else if (cells[column].Any(c => c is >= '1' and <= '9'))
            {
                // Blank or all noughts means it isn't known.
                unreadable = true;
            }
        }

        return column < 0 || (unreadable && booked.Count == 0) ? null : booked;
    }

    // "Choose Food Type" with "Hot Food~!" chosen, or a line that is itself "Hot food" or "Cold lunch box".
    // The title only counts when the option doesn't say: "Choose hot or cold food" isn't an answer.
    private static ImportedPartyFood? ParseFood(List<List<string>> lines)
    {
        HashSet<string> kinds = [.. lines
            .Where(x => ParseInt(x[ExtraQty]) > 0)
            .SelectMany(x => Food().Matches(x[ExtraOptions]) is { Count: > 0 } chosen ? chosen : Food().Matches(x[ExtraTitle]))
            .SelectMany(m => m.Groups["kind"].Captures)
            .Select(c => c.Value.ToLowerInvariant())];

        return (kinds.Contains("hot"), kinds.Contains("cold")) switch
        {
            (true, true) => ImportedPartyFood.Both,
            (true, false) => ImportedPartyFood.Hot,
            (false, true) => ImportedPartyFood.Cold,
            _ => null
        };
    }

    private static string? ParseRequest(List<List<string>> lines)
    {
        string text = string.Join("\n", lines
            .Where(x => LettersOnly(x[ExtraRequest]) != "requests" || LettersOnly(x[ExtraTitle]) != "title")
            .Select(x => string.Concat(x[ExtraRequest].Where(c => !char.IsControl(c))).Trim())
            .Where(x => x.Length > 0)
            .Distinct());

        if (text.Length > PartyBookingRequest.MaxLength)
        {
            // Never half of an emoji.
            int end = char.IsHighSurrogate(text[PartyBookingRequest.MaxLength - 1]) ? PartyBookingRequest.MaxLength - 1 : PartyBookingRequest.MaxLength;
            text = text[..end];
        }

        return text.Length == 0 ? null : text;
    }

    internal static string LettersOnly(string value) => string.Concat(value.Where(char.IsAsciiLetter)).ToLowerInvariant();

    internal static string Collapse(string? value) => WhitespaceRun().Replace(value ?? string.Empty, " ").Trim();

    // "Lewis Kelley,2016-01-02,Boy" -> name + DOB. The 1970-01-01 placeholder means "not entered".
    private static (string Name, DateOnly? Dob) ParseChild(string cell)
    {
        string[] parts = cell.Split(',', StringSplitOptions.TrimEntries);
        string name = parts.Length > 0 ? parts[0] : string.Empty;

        DateOnly? dob = null;
        if (parts.Length > 1 && DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            && parsed != new DateOnly(1970, 1, 1))
        {
            dob = parsed;
        }

        return (name, dob);
    }

    // Pulls up to two clock times out of free text, e.g. "11:30AM - 01:30PM", "4.30pm to 6.30pm",
    // "Adventure Play Party10:30AM - 12:30PM". A time with no am/pm takes it from the other one.
    internal static (TimeOnly? Start, TimeOnly? End) ParseTimes(string text)
    {
        MatchCollection matches = TimeToken().Matches(text);

        if (matches.Count == 0)
        {
            return (null, null);
        }

        List<(int Hour, int Minute, string? Meridiem)> raw = [];

        foreach (Match m in matches)
        {
            int hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);

            if (hour is < 0 or > 23 || minute > 59)
            {
                continue;
            }

            string? meridiem = m.Groups["ap"].Success ? m.Groups["ap"].Value.ToLowerInvariant() : null;
            raw.Add((hour, minute, meridiem));
        }

        if (raw.Count == 0)
        {
            return (null, null);
        }

        // Fill a missing am/pm from whichever one in the row has it.
        string? shared = raw.Select(x => x.Meridiem).FirstOrDefault(x => x is not null);

        TimeOnly? ToTime((int Hour, int Minute, string? Meridiem) t)
        {
            string? ap = t.Meridiem ?? shared;
            int hour = t.Hour;

            if (ap is not null)
            {
                hour %= 12;
                if (ap == "pm")
                {
                    hour += 12;
                }
            }

            return hour is >= 0 and <= 23 ? new TimeOnly(hour, t.Minute) : null;
        }

        TimeOnly? start = ToTime(raw[0]);
        TimeOnly? end = raw.Count > 1 ? ToTime(raw[1]) : null;

        return (start, end);
    }

    internal static decimal? ParseMoney(string cell)
    {
        string cleaned = MoneyChars().Replace(cell, string.Empty);
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) ? value : null;
    }

    internal static int ParseInt(string cell)
    {
        string digits = NonDigits().Replace(cell, string.Empty);
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }

    internal static DateOnly? ParseUkDate(string value) =>
        DateOnly.TryParseExact(value, "dd-MM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date) ? date : null;

    [GeneratedRegex(@"^(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)\s+(?<date>\d{2}-\d{2}-\d{4})$", RegexOptions.IgnoreCase)]
    internal static partial Regex DayHeader();

    [GeneratedRegex(@"^Totals for (?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex DayTotals();

    [GeneratedRegex(@"^\d+$")]
    internal static partial Regex AllDigits();

    [GeneratedRegex(@"(?<h>\d{1,2})[:.](?<m>\d{2})\s*(?<ap>am|pm)?", RegexOptions.IgnoreCase)]
    private static partial Regex TimeToken();

    [GeneratedRegex(@"(?<!\b(?:hot|cold)\s*(?:\bor\b|/)\s*)\b(?:(?<kind>hot|cold)\s*(?:\band\b|&|\+)\s*)?(?<kind>hot|cold)\s+(?:food|lunch|meal)", RegexOptions.IgnoreCase)]
    private static partial Regex Food();

    [GeneratedRegex(@"[^\s/,;<>]+@[^\s/,;<>]+")]
    private static partial Regex Email();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@"[^0-9.\-]")]
    private static partial Regex MoneyChars();

    [GeneratedRegex(@"[^0-9]")]
    private static partial Regex NonDigits();
}
