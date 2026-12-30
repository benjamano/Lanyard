using Lanyard.Application.Services.Export;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using System.Globalization;
using System.Text;

namespace Lanyard.Application.Services.Checklists;

// One CSV row per live reading of a task, oldest first: the evidence a food safety or equipment
// check asks for. Times are venue-local; each row keeps the range it was judged against that day.
public static class ChecklistReadingsExportBuilder
{
    public static readonly string[] Header =
    [
        "Date", "Time", "Location", "Checklist", "Task", "Reading", "Unit", "Lowest acceptable", "Highest acceptable", "Status", "Ticked by", "Ticked on", "Note"
    ];

    public static ChecklistExportFile Build(ChecklistReadingHistory history)
    {
        StringBuilder csv = new();
        CsvWriter.AppendRow(csv, Header);

        foreach (ChecklistReadingPoint point in history.Points)
        {
            CsvWriter.AppendRow(csv,
            [
                point.VenueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                RotaTime.ToVenueLocal(point.CompletedUtc).ToString("HH:mm", CultureInfo.InvariantCulture),
                CsvWriter.Text(history.LocationName),
                CsvWriter.Text(point.ChecklistName),
                CsvWriter.Text(point.TaskTitle),
                CsvWriter.Number(point.Reading, "0.##"),
                CsvWriter.Text(point.Unit),
                CsvWriter.Number(point.MinReading, "0.##"),
                CsvWriter.Number(point.MaxReading, "0.##"),
                StatusText(point.Status),
                CsvWriter.Text(point.TickedBy),
                MethodText(point.Method),
                CsvWriter.Text(point.Note)
            ]);
        }

        string safeTitle = new([.. history.TaskTitle.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-')]);
        string slug = string.Join('-', safeTitle.Split('-', StringSplitOptions.RemoveEmptyEntries));
        string fileName = $"readings-{(slug.Length == 0 ? "task" : slug)}-{history.From:yyyy-MM-dd}-to-{history.To:yyyy-MM-dd}.csv";

        return new ChecklistExportFile(fileName, "text/csv", CsvWriter.ToBytes(csv));
    }

    public static string StatusText(ChecklistReadingStatus status) => status switch
    {
        ChecklistReadingStatus.TooLow => "Too low",
        ChecklistReadingStatus.TooHigh => "Too high",
        ChecklistReadingStatus.InRange => "In range",
        _ => "No range"
    };

    private static string MethodText(ChecklistCompletionMethod method) => method switch
    {
        ChecklistCompletionMethod.Terminal => "Clock-in terminal",
        ChecklistCompletionMethod.Manager => "Checklists today",
        ChecklistCompletionMethod.Kiosk => "Kiosk",
        _ => "Phone"
    };
}
