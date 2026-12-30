using Lanyard.Infrastructure.DTO.Training;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Training;

[TestClass]
public class CourseResumeTests
{
    private static readonly Guid One = Guid.NewGuid();
    private static readonly Guid Two = Guid.NewGuid();
    private static readonly Guid Three = Guid.NewGuid();
    private static readonly Guid[] Sections = [One, Two, Three];

    [TestMethod]
    public void From_NothingReached_StartsAtTheFirstSectionWithNothingRead()
    {
        CourseResume resume = CourseResume.From(Sections, []);

        Assert.AreEqual(0, resume.StartStepIndex);
        Assert.AreEqual(0, resume.ReadStepIndexes.Count);
    }

    [TestMethod]
    public void From_OnlyTheFirstReached_StartsAtTheFirstSectionWithNothingRead()
    {
        CourseResume resume = CourseResume.From(Sections, [One]);

        Assert.AreEqual(0, resume.StartStepIndex);
        Assert.AreEqual(0, resume.ReadStepIndexes.Count);
    }

    [TestMethod]
    public void From_ReachedTheThird_OpensOnItWithTheEarlierOnesRead()
    {
        CourseResume resume = CourseResume.From(Sections, [One, Two, Three]);

        Assert.AreEqual(2, resume.StartStepIndex);
        CollectionAssert.AreEqual(new[] { 0, 1 }, resume.ReadStepIndexes.ToArray());
    }

    [TestMethod]
    public void From_TheFurthestSectionIsNotCountedAsRead()
    {
        // Reaching a section is not reading it: the player still asks for a scroll to the bottom.
        CourseResume resume = CourseResume.From(Sections, [One, Two]);

        Assert.AreEqual(1, resume.StartStepIndex);
        CollectionAssert.DoesNotContain(resume.ReadStepIndexes.ToArray(), 1);
    }

    [TestMethod]
    public void From_ASectionRemovedFromTheCourse_IsIgnored()
    {
        CourseResume resume = CourseResume.From(Sections, [One, Two, Guid.NewGuid()]);

        Assert.AreEqual(1, resume.StartStepIndex);
    }

    [TestMethod]
    public void From_ASectionAddedBeforeTheFurthest_IsWhereItOpensAndStaysLocked()
    {
        // Reached One and Three, then Two was added between them: Two has never been opened, so
        // the course opens there and it is not unlocked.
        CourseResume resume = CourseResume.From(Sections, [One, Three]);

        Assert.AreEqual(1, resume.StartStepIndex);
        CollectionAssert.AreEqual(new[] { 0 }, resume.ReadStepIndexes.ToArray());
    }

    [TestMethod]
    public void AllRead_OpensEverySectionFromTheFirst()
    {
        CourseResume resume = CourseResume.AllRead(3);

        Assert.AreEqual(0, resume.StartStepIndex);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, resume.ReadStepIndexes.ToArray());
    }
}
