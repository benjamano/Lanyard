using Lanyard.Infrastructure.DTO.Training;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Training;

[TestClass]
public class TrainingDurationTests
{
    [TestMethod]
    public void Total_AddsTheSectionsThatHaveATime()
    {
        // Two four-minute sections read a day apart are eight minutes of training, not 1,440.
        Assert.AreEqual(8, TrainingDuration.Total([4, 4, null]));
    }

    [TestMethod]
    public void Total_NoSectionFinishedYet_IsNull()
    {
        Assert.IsNull(TrainingDuration.Total([null, null]));
        Assert.IsNull(TrainingDuration.Total([]));
    }

    [TestMethod]
    [DataRow(0.5, "30 sec")]
    [DataRow(0.995, "1 min")]
    [DataRow(8, "8 min")]
    [DataRow(59.4, "59 min")]
    [DataRow(60, "1 hr")]
    [DataRow(65, "1 hr 5 min")]
    [DataRow(1440, "24 hr")]
    public void Format_UsesSecondsMinutesAndHours(double minutes, string expected)
    {
        Assert.AreEqual(expected, TrainingDuration.Format(minutes));
    }
}
