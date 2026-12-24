namespace Lanyard.Infrastructure.DTO.Training
{
    /// <summary>How long someone spent in a course's sections, in words a manager can read at a glance.</summary>
    public static class TrainingDuration
    {
        /// <summary>The sum of the sections that have a time; null when none has one yet.</summary>
        public static double? Total(IEnumerable<double?> sectionMinutes)
        {
            double total = 0;
            bool any = false;

            foreach (double? minutes in sectionMinutes)
            {
                if (minutes.HasValue)
                {
                    total += minutes.Value;
                    any = true;
                }
            }

            return any ? total : null;
        }

        /// <summary>"40 sec", "8 min", "1 hr 5 min", "2 hr".</summary>
        public static string Format(double minutes)
        {
            // Rounded to whole seconds first, so 59.7 seconds is "1 min" and never "60 sec".
            int seconds = (int)Math.Round(Math.Max(minutes, 0) * 60);

            if (seconds < 60)
            {
                return $"{seconds} sec";
            }

            int whole = Math.Max(1, (int)Math.Round(minutes));

            if (whole < 60)
            {
                return $"{whole} min";
            }

            int hours = whole / 60;
            int rest = whole % 60;

            return rest == 0 ? $"{hours} hr" : $"{hours} hr {rest} min";
        }
    }
}
