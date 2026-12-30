namespace Lanyard.App.Components.Music;

// The words for where an added song landed, shared by everything that adds songs to a queue.
public static class MusicQueueText
{
    /// <param name="position">From IMusicPlayerService.AddToQueue: 0 = playing now, else its place from 1.</param>
    public static string Added(int position) => position switch
    {
        0 => "Nothing else was loaded, so it's playing now.",
        1 => "Added. It plays next.",
        _ => $"Added. It's {Ordinal(position)} in the queue."
    };

    public static string Ordinal(int n)
    {
        int lastTwo = n % 100;
        string suffix = lastTwo is >= 11 and <= 13 ? "th" : (n % 10) switch
        {
            1 => "st",
            2 => "nd",
            3 => "rd",
            _ => "th"
        };

        return $"{n}{suffix}";
    }
}
