using Lanyard.App.Components.Checklists;
using Lanyard.App.Extensions;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Components;

[TestClass]
public class ManagerListTextTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    [DataRow(ChecklistRunStatus.Complete, true, 1, true)]
    [DataRow(ChecklistRunStatus.Complete, false, -600, true)]
    [DataRow(ChecklistRunStatus.NotStarted, true, 121, true)]
    [DataRow(ChecklistRunStatus.NotStarted, true, null, true)]
    [DataRow(ChecklistRunStatus.NotStarted, true, 120, false)]
    [DataRow(ChecklistRunStatus.NotStarted, false, null, false)]
    [DataRow(ChecklistRunStatus.InProgress, true, 600, false)]
    [DataRow(ChecklistRunStatus.Missed, true, -10, false)]
    [DataRow(ChecklistRunStatus.Missed, false, -600, false)]
    public void StartsFolded_OnlyWhenDoneOrNotNeededYet(ChecklistRunStatus status, bool isToday, int? dueInMinutes, bool expected)
    {
        ChecklistRunView run = new(Guid.NewGuid(), Guid.NewGuid(), "Opening", null, new DateOnly(2026, 12, 21),
            dueInMinutes is int minutes ? Now.AddMinutes(minutes) : null, status, 0, 3, true, null, []);

        Assert.AreEqual(expected, ChecklistDisplay.StartsFolded(run, isToday, Now));
    }

    [TestMethod]
    [DataRow(4, true)]
    [DataRow(12, false)]
    public void StartsFolded_LeavesAReadingOutOfRangeInView(int reading, bool expected)
    {
        ChecklistTickView tick = new(Guid.NewGuid(), "u", "Sam", Now, ChecklistCompletionMethod.Manager, null, reading);
        ChecklistItemView fridge = new(Guid.NewGuid(), "Fridge", null, ChecklistResponse.Number, "°C", tick, null, 0, 5);
        ChecklistRunView run = new(Guid.NewGuid(), Guid.NewGuid(), "Opening", null, new DateOnly(2026, 12, 21),
            null, ChecklistRunStatus.Complete, 1, 1, true, null, [fridge]);

        Assert.AreEqual(expected, ChecklistDisplay.StartsFolded(run, true, Now));
    }

    // 2020 is never the current year, so the year is always written.
    private static readonly DateTime Due = new(2020, 1, 12, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Done = new(2020, 1, 9, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void Summary_SaysWhatMattersMost()
    {
        Assert.AreEqual("No due date", Assignment(null, null).Summary());
        Assert.AreEqual("Due 12 Jan 2020", Assignment(Due, null).Summary());
        Assert.AreEqual("Due 12 Jan 2020, last score 60%", Assignment(Due, null, (1, 40, false), (2, 60, false)).Summary());
        Assert.AreEqual("Completed 9 Jan 2020", Assignment(Due, Done).Summary());
        Assert.AreEqual("Passed 9 Jan 2020, 95%", Assignment(Due, Done, (2, 95, true), (1, 40, false)).Summary());
        Assert.AreEqual("Passed 9 Jan 2020, 95%", Assignment(Due, Done, (1, 95, true), (2, 40, false)).Summary());
    }

    // Saved as the last moment of the day in UTC, which in summer is the next day in the UK.
    [TestMethod]
    public void Summary_KeepsASummerDueDateOnItsOwnDay()
    {
        DateTime endOfDay = new DateTime(2020, 7, 12, 0, 0, 0, DateTimeKind.Utc).AddDays(1).AddTicks(-1);

        Assert.AreEqual("Due 12 Jul 2020", Assignment(endOfDay, null).Summary());
    }

    private static CourseAssignment Assignment(DateTime? due, DateTime? completed, params (int Number, int Score, bool Passed)[] attempts) => new()
    {
        UserId = "u",
        CourseId = Guid.NewGuid(),
        DueDate = due,
        CompletedDate = completed,
        Attempts = [.. attempts.Select(x => new CourseQuizAttempt { AssignmentId = Guid.NewGuid(), AttemptNumber = x.Number, ScorePercent = x.Score, Passed = x.Passed })]
    };
}
