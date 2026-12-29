using Lanyard.Application.Services.Export;
using Lanyard.Infrastructure.DTO.Insights;
using System.Globalization;
using System.Text;

namespace Lanyard.Application.Services.Insights;

// One CSV row per venue hour that was open or had anything in it. Deliberately aggregate only:
// no staff or party names, no contact details or allergies, and no pay or prices, so the file is
// safe to pass around. The party columns go on the end, so a spreadsheet built on the old columns
// keeps working, and only appear for a company using Parties. The session column goes after those, for a
// location whose sessions are brought in.
public static class InsightsExportBuilder
{
    public static readonly string[] Header =
    [
        "Date", "Day", "Hour", "Open", "Part of day", "Games", "Players", "Clocked hours", "Rota hours", "Games per staff hour"
    ];

    public static readonly string[] PartyHeader =
    [
        "Walk-in games", "Party games", "Parties on", "Expected children"
    ];

    public static readonly string[] SessionHeader =
    [
        "Booked into sessions"
    ];

    public static string[] HeaderFor(InsightsSummary summary) =>
        [.. Header, .. summary.HasPartyData ? PartyHeader : [], .. summary.HasSessionData ? SessionHeader : []];

    public static byte[] Build(InsightsSummary summary)
    {
        StringBuilder csv = new();
        CsvWriter.AppendRow(csv, HeaderFor(summary));

        foreach (InsightsSlot slot in summary.Figures.Slots)
        {
            decimal? rate = slot.ClockedHours > 0 ? slot.Games / slot.ClockedHours : null;

            List<string> row =
            [
                slot.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                slot.Date.DayOfWeek.ToString(),
                $"{slot.Hour:00}:00",
                slot.IsOpen ? "Yes" : "No",
                CsvWriter.Text(slot.Daypart),
                CsvWriter.Number(slot.Games),
                CsvWriter.Number(slot.Players),
                CsvWriter.Number(slot.ClockedHours, "0.00"),
                CsvWriter.Number(slot.RotaHours, "0.00"),
                CsvWriter.Number(rate, "0.00")
            ];

            if (summary.HasPartyData)
            {
                row.AddRange(
                [
                    CsvWriter.Number(slot.WalkInGames),
                    CsvWriter.Number(slot.PartyGames),
                    CsvWriter.Number(slot.Parties),
                    CsvWriter.Number(slot.ExpectedChildren)
                ]);
            }

            if (summary.HasSessionData)
            {
                row.Add(slot.BookedPeople is int booked ? CsvWriter.Number(booked) : string.Empty);
            }

            CsvWriter.AppendRow(csv, row);
        }

        return CsvWriter.ToBytes(csv);
    }

    public static string FileName(InsightsSummary summary)
    {
        string location = new([.. summary.LocationName.Select(c => char.IsLetterOrDigit(c) ? c : '-')]);
        return $"Insights {location.Trim('-')} {summary.From:yyyy-MM-dd} to {summary.To:yyyy-MM-dd}.csv";
    }
}
