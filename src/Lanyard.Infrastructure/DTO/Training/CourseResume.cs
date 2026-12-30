namespace Lanyard.Infrastructure.DTO.Training
{
    /// <summary>
    /// Where the course player opens for someone coming back to a course, and which sections they
    /// have already read to the end. Worked out from the sections they have opened before. A section
    /// they opened that comes before the furthest one counts as read, because the player only lets
    /// someone past a section once they have scrolled to the bottom of it. The furthest one doesn't:
    /// opening a section isn't reading it. The player opens on the first section that isn't read,
    /// which is the furthest one unless a section has been added or moved in front of it since.
    /// </summary>
    public sealed record CourseResume(int StartStepIndex, IReadOnlyList<int> ReadStepIndexes)
    {
        public static readonly CourseResume FromTheStart = new(0, []);

        /// <param name="orderedSectionIds">The course's sections in the order the player shows them.</param>
        /// <param name="reachedSectionIds">Sections this person has opened; ones no longer in the course are ignored.</param>
        public static CourseResume From(IReadOnlyList<Guid> orderedSectionIds, IEnumerable<Guid> reachedSectionIds)
        {
            HashSet<Guid> reached = [.. reachedSectionIds];
            int furthest = -1;

            for (int i = 0; i < orderedSectionIds.Count; i++)
            {
                if (reached.Contains(orderedSectionIds[i]))
                {
                    furthest = i;
                }
            }

            if (furthest <= 0)
            {
                return FromTheStart;
            }

            List<int> read = [.. Enumerable.Range(0, furthest).Where(i => reached.Contains(orderedSectionIds[i]))];
            int start = Enumerable.Range(0, furthest + 1).First(i => !read.Contains(i));

            return new CourseResume(start, read);
        }

        /// <summary>A finished course: every section open for re-reading, from the first.</summary>
        public static CourseResume AllRead(int sectionCount) => new(0, [.. Enumerable.Range(0, sectionCount)]);
    }
}
