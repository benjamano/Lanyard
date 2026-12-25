using System.Globalization;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.App.Components.Rota;

/// <summary>
/// The hours a day of the rota is drawn across, and where a shift sits in them. Venue wall-clock
/// hours from midnight of the shift's own day, so one that ends at 01:00 ends at 25.
/// </summary>
public readonly record struct RotaDayScale(int From, int To)
{
    private const int ShortestSpan = 8;

    private static readonly RotaDayScale Usual = new(10, 18);

    // Taken from the whole week, so the hours stay put when moving from one day to the next.
    public static RotaDayScale For(IEnumerable<Shift> shifts)
    {
        List<(double Start, double End)> hours = [.. shifts.Select(Hours)];

        if (hours.Count == 0)
        {
            return Usual;
        }

        int from = (int)Math.Floor(hours.Min(x => x.Start));
        int to = (int)Math.Ceiling(hours.Max(x => x.End));

        if (to - from < ShortestSpan)
        {
            // Widened up to midnight, but never back over a shift that ends after it.
            to = Math.Max(to, Math.Min(24, from + ShortestSpan));
            from = Math.Min(from, to - ShortestSpan);
        }

        return new RotaDayScale(from, to);
    }

    public static (double Start, double End) Hours(Shift shift)
    {
        DateTime start = RotaTime.ToVenueLocal(shift.StartUtc);
        DateTime end = RotaTime.ToVenueLocal(shift.EndUtc);

        return (start.TimeOfDay.TotalHours, (end - start.Date).TotalHours);
    }

    public int Span => To - From;

    public double Left(double hour) => (hour - From) / Span * 100;

    public double Width(Shift shift)
    {
        (double start, double end) = Hours(shift);

        return (end - start) / Span * 100;
    }

    // Few enough to read across a phone, and never on the edge, where half of one would be cut off.
    public IEnumerable<int> Ticks
    {
        get
        {
            int from = From;
            int step = Span switch { <= 8 => 1, <= 14 => 2, <= 20 => 3, _ => 4 };

            return Enumerable.Range(from + 1, Span - 1).Where(x => x % step == 0);
        }
    }

    // Every hour, for a computer.
    public IEnumerable<int> Hourly => Enumerable.Range(From, Span);

    public static string TickLabel(int hour) => (hour % 24).ToString("00", CultureInfo.InvariantCulture);

    public static string Percent(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

    // Shifts that overlap (a removed one beside its replacement) go on lines of their own.
    public static IReadOnlyList<(Shift Shift, int Line)> Lines(IEnumerable<Shift> shifts)
    {
        List<DateTime> lineEnds = [];
        List<(Shift, int)> placed = [];

        foreach (Shift shift in shifts.OrderBy(x => x.StartUtc).ThenBy(x => x.EndUtc))
        {
            int line = lineEnds.FindIndex(end => end <= shift.StartUtc);

            if (line < 0)
            {
                line = lineEnds.Count;
                lineEnds.Add(shift.EndUtc);
            }
            else
            {
                lineEnds[line] = shift.EndUtc;
            }

            placed.Add((shift, line));
        }

        return placed;
    }
}
