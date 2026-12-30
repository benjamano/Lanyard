using Lanyard.Infrastructure.DTO.Training;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Training;

[TestClass]
public class QuizRetryTests
{
    private static readonly Guid Q1 = Guid.NewGuid();
    private static readonly Guid Q2 = Guid.NewGuid();
    private static readonly Guid Q3 = Guid.NewGuid();
    private static readonly Guid[] Questions = [Q1, Q2, Q3];

    [TestMethod]
    public void ClearIncorrect_KeepsTheRightAnswers_AndRemovesTheWrongOnes()
    {
        Guid right = Guid.NewGuid();
        Dictionary<Guid, Guid> answers = new() { [Q1] = right, [Q2] = Guid.NewGuid(), [Q3] = Guid.NewGuid() };
        QuizGradeResult result = new(33, false, 1, [new(Q1, true), new(Q2, false), new(Q3, false)]);

        QuizRetry.ClearIncorrect(answers, result);

        Assert.AreEqual(1, answers.Count);
        Assert.AreEqual(right, answers[Q1]);
    }

    [TestMethod]
    public void ClearIncorrect_RemovesAnAnswerTheResultSaysNothingAbout()
    {
        Dictionary<Guid, Guid> answers = new() { [Q1] = Guid.NewGuid(), [Q2] = Guid.NewGuid() };
        QuizGradeResult result = new(50, false, 1, [new(Q1, true)]);

        QuizRetry.ClearIncorrect(answers, result);

        Assert.IsTrue(answers.ContainsKey(Q1));
        Assert.IsFalse(answers.ContainsKey(Q2));
    }

    [TestMethod]
    public void FirstUnansweredIndex_IsTheFirstQuestionWithoutAnAnswer()
    {
        Dictionary<Guid, Guid> answers = new() { [Q1] = Guid.NewGuid(), [Q3] = Guid.NewGuid() };

        Assert.AreEqual(1, QuizRetry.FirstUnansweredIndex(Questions, answers));
    }

    [TestMethod]
    public void FirstUnansweredIndex_IsTheFirstQuestion_WhenAllAreAnswered()
    {
        Dictionary<Guid, Guid> answers = new() { [Q1] = Guid.NewGuid(), [Q2] = Guid.NewGuid(), [Q3] = Guid.NewGuid() };

        Assert.AreEqual(0, QuizRetry.FirstUnansweredIndex(Questions, answers));
    }
}
