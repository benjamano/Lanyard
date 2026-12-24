namespace Lanyard.Infrastructure.DTO.Training
{
    /// <summary>
    /// When a course still to do is due, for My training and the course page, and how late it is once
    /// that day has passed. The count and its unit are joined by non-breaking spaces, so a narrow row
    /// never breaks "3 days late" in the middle.
    /// </summary>
    public static class TrainingDueText
    {
        private const char Nbsp = '\u00A0';

        /// <summary>The line under a course on My training: "Due in 5 days, Mon 28 Dec".</summary>
        public static string For(DateOnly? dueDay, DateOnly today)
        {
            if (dueDay is not DateOnly due)
            {
                return "No due date";
            }

            int days = due.DayNumber - today.DayNumber;

            return days switch
            {
                0 => "Due today",
                1 => "Due tomorrow",
                > 1 and < 14 => $"Due in {days}{Nbsp}days, {due:ddd d MMM}",
                _ => Badge(due, today)
            };
        }

        /// <summary>The short form beside a course's title: "Due 28 Dec", or "Due 20 Dec, 3 days late".</summary>
        public static string Badge(DateOnly due, DateOnly today)
        {
            int daysLate = today.DayNumber - due.DayNumber;

            // The year only when it isn't this one.
            string date = due.Year == today.Year ? due.ToString("d MMM") : due.ToString("d MMM yyyy");

            return daysLate switch
            {
                > 1 => $"Due {date}, {daysLate}{Nbsp}days{Nbsp}late",
                1 => $"Due {date}, 1{Nbsp}day{Nbsp}late",
                _ => $"Due {date}"
            };
        }
    }
}
