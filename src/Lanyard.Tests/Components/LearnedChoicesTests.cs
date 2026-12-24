using Lanyard.App.Components.Rota;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;

namespace Lanyard.Tests.Components;

[TestClass]
public class LearnedChoicesTests
{
    private static readonly Guid Position = Guid.NewGuid();

    private static LearnedLine Line(int seen = 8, int open = 8) => new(Position, "Marshal", 1, false, [], seen, open);

    private static LearnedTemplate Template(int hour, LearnedStatus status = LearnedStatus.New, params LearnedLine[] lines) =>
        new($"Monday {hour}", DayOfWeek.Monday, new TimeOnly(hour, 0), new TimeOnly(hour + 5, 0), 30,
            lines.Length == 0 ? [Line()] : [.. lines], status, null, []);

    private static LearnedHireStaffing Staffing(bool alreadySet = false) => new(default(PrivateHireKind), Position, "Marshal", 1, 3, alreadySet);

    private static TemplateLearningResult Learned(LearnedTemplate[] templates, params LearnedHireStaffing[] staffing) =>
        new(new DateOnly(2026, 10, 26), new DateOnly(2026, 12, 20), 136, 0, [.. templates], [.. staffing], null);

    [TestMethod]
    public void EverythingNewOrChanged_IsChosenToStartWith()
    {
        LearnedChoices choices = new()
        {
            Result = Learned([Template(9), Template(10, LearnedStatus.Changed), Template(11, LearnedStatus.Same)], Staffing(), Staffing(alreadySet: true))
        };

        Assert.AreEqual("9, 10", string.Join(", ", choices.ChosenTemplates.Select(x => x.StartTime.Hour)));
        Assert.AreEqual(1, choices.ChosenStaffing.Count());
        Assert.IsFalse(choices.IsEdited);
        Assert.AreEqual("2 templates and 1 private hire rule chosen", choices.Summary);
    }

    [TestMethod]
    public void Unticking_IsAnEdit_AndTickingAgainIsNot()
    {
        LearnedTemplate nine = Template(9);
        LearnedChoices choices = new() { Result = Learned([nine, Template(10)]) };

        choices.Choose(nine, false);

        Assert.IsFalse(choices.IsChosen(nine));
        Assert.IsTrue(choices.IsEdited);
        Assert.AreEqual("1 template chosen", choices.Summary);

        choices.Choose(nine, true);

        Assert.IsFalse(choices.IsEdited);
    }

    [TestMethod]
    public void LearningAgain_KeepsWhatWasUnticked()
    {
        LearnedChoices choices = new() { Result = Learned([Template(9), Template(10)]) };
        choices.Choose(Template(9), false);

        choices.Result = Learned([Template(9), Template(10), Template(11)]);

        Assert.AreEqual("10, 11", string.Join(", ", choices.ChosenTemplates.Select(x => x.StartTime.Hour)));
    }

    [TestMethod]
    public void AnUntickedTemplate_ThatIsNoLongerSuggested_IsNotAnEdit()
    {
        LearnedChoices choices = new() { Result = Learned([Template(9), Template(10)]) };
        choices.Choose(Template(9), false);

        choices.Result = Learned([Template(10)]);

        Assert.IsFalse(choices.IsEdited);
    }

    [TestMethod]
    public void Summary_SaysWhenNothingIsChosen()
    {
        LearnedChoices choices = new() { Result = Learned([Template(9, LearnedStatus.Same)]) };

        Assert.AreEqual("Nothing chosen", choices.Summary);
    }

    [TestMethod]
    [DataRow(8, 8, "Every Monday")]
    [DataRow(7, 8, "7 of 8 Mondays")]
    public void HowOften_CountsTheDays(int seen, int open, string expected)
    {
        Assert.AreEqual(expected, LearnedChoices.HowOften(Line(seen, open), DayOfWeek.Monday));
    }

    [TestMethod]
    public void RunsTogether_OnlyWhenEveryPositionRanTheSameDays()
    {
        Assert.IsTrue(LearnedChoices.RunsTogether(Template(9, LearnedStatus.New, Line(), Line()), out string? howOften));
        Assert.AreEqual("Every Monday", howOften);
        Assert.IsFalse(LearnedChoices.RunsTogether(Template(9, LearnedStatus.New, Line(), Line(5)), out _));
    }
}
