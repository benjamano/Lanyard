namespace Lanyard.Infrastructure.DTO.Training
{
    /// <summary>
    /// Trying a failed quiz again: the answers that were right stay, the ones that were wrong (or
    /// never given) are cleared, and the player goes to the first question that needs an answer.
    /// </summary>
    public static class QuizRetry
    {
        /// <summary>Removes every answer the last attempt didn't mark correct.</summary>
        public static void ClearIncorrect(Dictionary<Guid, Guid> answers, QuizGradeResult lastResult)
        {
            HashSet<Guid> correct = [.. lastResult.QuestionResults.Where(x => x.WasCorrect).Select(x => x.QuestionId)];

            foreach (Guid questionId in answers.Keys.Where(x => !correct.Contains(x)).ToList())
            {
                answers.Remove(questionId);
            }
        }

        /// <summary>The first question, in the order shown, with no answer; the first one when all have.</summary>
        public static int FirstUnansweredIndex(IReadOnlyList<Guid> orderedQuestionIds, IReadOnlyDictionary<Guid, Guid> answers)
        {
            for (int i = 0; i < orderedQuestionIds.Count; i++)
            {
                if (!answers.ContainsKey(orderedQuestionIds[i]))
                {
                    return i;
                }
            }

            return 0;
        }
    }
}
