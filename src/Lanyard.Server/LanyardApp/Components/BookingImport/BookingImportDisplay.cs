using Lanyard.Application.Services.BookingImport;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.App.Components.BookingImport;

// How an import run's status reads on screen. The tone keeps colour decisions out of the markup and
// independent of Fluent UI, so this can be unit-tested; the page maps a tone to an icon and colour.
public enum BookingImportTone
{
    Positive,
    Caution,
    Negative,
    Neutral
}

public static class BookingImportDisplay
{
    public static string StatusLabel(BookingImportRunStatus status) => status switch
    {
        BookingImportRunStatus.Success => "Success",
        BookingImportRunStatus.PartialSuccess => "Partial",
        BookingImportRunStatus.NoChanges => "No changes",
        BookingImportRunStatus.LoginFailed => "Sign-in failed",
        BookingImportRunStatus.Failed => "Failed",
        BookingImportRunStatus.Skipped => "Skipped",
        _ => "Unknown"
    };

    public static BookingImportTone StatusTone(BookingImportRunStatus status) => status switch
    {
        BookingImportRunStatus.Success => BookingImportTone.Positive,
        BookingImportRunStatus.NoChanges => BookingImportTone.Positive,
        BookingImportRunStatus.PartialSuccess => BookingImportTone.Caution,
        BookingImportRunStatus.LoginFailed => BookingImportTone.Negative,
        BookingImportRunStatus.Failed => BookingImportTone.Negative,
        BookingImportRunStatus.Skipped => BookingImportTone.Neutral,
        _ => BookingImportTone.Neutral
    };

    public static string TriggerLabel(BookingImportTrigger trigger) => trigger switch
    {
        BookingImportTrigger.Scheduled => "Scheduled",
        BookingImportTrigger.Manual => "Run now",
        BookingImportTrigger.PastSessions => "Past sessions",
        _ => trigger.ToString()
    };

    // "12 new, 3 updated" / "Nothing to import" / "2 couldn't be imported". A compact line for the
    // history row, driven by the counts rather than the status.
    public static string Counts(BookingImportRunView run)
    {
        List<string> parts = [];

        if (run.Imported > 0)
        {
            parts.Add($"{run.Imported} new");
        }

        if (run.Updated > 0)
        {
            parts.Add($"{run.Updated} updated");
        }

        if (run.Failed > 0)
        {
            parts.Add(run.Failed == 1 ? "1 couldn't be imported" : $"{run.Failed} couldn't be imported");
        }

        if (run.SessionsChanged > 0)
        {
            parts.Add(run.SessionsChanged == 1 ? "1 session changed" : $"{run.SessionsChanged:N0} sessions changed");
        }

        if (parts.Count == 0)
        {
            return run.BookingsSeen + run.SessionsSeen == 0 ? "No bookings found" : "Nothing changed";
        }

        return string.Join(", ", parts);
    }

    // What went wrong, with the parties and with the sessions.
    public static string? Problems(BookingImportRunView run) =>
        string.Join(" ", new[] { run.Error, run.SessionsError }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()) is { Length: > 0 } text ? text : null;

    // What Run now says when it's done.
    public static (BookingImportTone Tone, string Text) Finished(BookingImportRunView run) => run.Status switch
    {
        BookingImportRunStatus.PartialSuccess => (BookingImportTone.Caution, $"Import partly finished: {Counts(run)}. {Problems(run)}".TrimEnd()),
        BookingImportRunStatus.Success or BookingImportRunStatus.NoChanges => (BookingImportTone.Positive, $"Import finished: {Counts(run)}."),
        _ => (BookingImportTone.Negative, $"Import {StatusLabel(run.Status).ToLowerInvariant()}: {Problems(run)}")
    };

    // "2 minutes ago" style relative time for the most recent run.
    public static string Ago(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalMinutes < 1)
        {
            return "just now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            int minutes = (int)elapsed.TotalMinutes;
            return minutes == 1 ? "1 minute ago" : $"{minutes} minutes ago";
        }

        if (elapsed.TotalHours < 24)
        {
            int hours = (int)elapsed.TotalHours;
            return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
        }

        int days = (int)elapsed.TotalDays;
        return days == 1 ? "1 day ago" : $"{days} days ago";
    }
}
