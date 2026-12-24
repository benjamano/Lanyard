using Lanyard.Infrastructure.DTO.Training;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Training;

[TestClass]
public class TrainingDueTextTests
{
    private static readonly DateOnly Today = new(2026, 12, 23);

    [TestMethod]
    public void NoDueDate_SaysSo()
    {
        Assert.AreEqual("No due date", TrainingDueText.For(null, Today));
    }

    [TestMethod]
    public void Overdue_GivesTheDateAndHowLate_WithoutABreakInsideTheCount()
    {
        Assert.AreEqual("Due 20 Dec, 3\u00A0days\u00A0late", TrainingDueText.For(new DateOnly(2026, 12, 20), Today));
    }

    [TestMethod]
    public void OverdueByOneDay_IsSingular()
    {
        Assert.AreEqual("Due 22 Dec, 1\u00A0day\u00A0late", TrainingDueText.For(new DateOnly(2026, 12, 22), Today));
    }

    [TestMethod]
    public void OverdueFromAnotherYear_KeepsTheYear()
    {
        Assert.AreEqual("Due 30 Nov 2025, 388\u00A0days\u00A0late", TrainingDueText.For(new DateOnly(2025, 11, 30), Today));
    }

    [TestMethod]
    public void TodayAndTomorrow_AreNamed()
    {
        Assert.AreEqual("Due today", TrainingDueText.For(Today, Today));
        Assert.AreEqual("Due tomorrow", TrainingDueText.For(Today.AddDays(1), Today));
    }

    [TestMethod]
    public void WithinTwoWeeks_CountsTheDays()
    {
        Assert.AreEqual("Due in 5\u00A0days, Mon 28 Dec", TrainingDueText.For(new DateOnly(2026, 12, 28), Today));
    }

    [TestMethod]
    public void FurtherAhead_IsJustTheDate_WithTheYearWhenItIsNotThisOne()
    {
        Assert.AreEqual("Due 20 Jan 2027", TrainingDueText.For(new DateOnly(2027, 1, 20), Today));
        Assert.AreEqual("Due 20 Jun", TrainingDueText.For(new DateOnly(2026, 6, 20), new DateOnly(2026, 3, 1)));
    }

    [TestMethod]
    public void Badge_IsTheDate_AndHowLateOncePassed()
    {
        Assert.AreEqual("Due 28 Dec", TrainingDueText.Badge(new DateOnly(2026, 12, 28), Today));
        Assert.AreEqual("Due 23 Dec", TrainingDueText.Badge(Today, Today));
        Assert.AreEqual("Due 20 Jan 2027", TrainingDueText.Badge(new DateOnly(2027, 1, 20), Today));
        Assert.AreEqual("Due 20 Dec, 3\u00A0days\u00A0late", TrainingDueText.Badge(new DateOnly(2026, 12, 20), Today));
    }
}
