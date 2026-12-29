using Lanyard.App.Components.Clients;
using Lanyard.App.Components.UI;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Clients;

[TestClass]
public class KioskSelfTestDisplayTests
{
    private static readonly DateTime Now = new(2026, 10, 19, 14, 0, 0, DateTimeKind.Utc);

    private static KioskSelfTestRunView Run(ClientSelfTestStatus status = ClientSelfTestStatus.Completed, params SelfTestOutcome[] outcomes)
    {
        return new KioskSelfTestRunView
        {
            Status = status,
            RequestedAtUtc = Now.AddDays(-2),
            Groups =
            [
                new KioskSelfTestGroupView
                {
                    Group = SelfTestCheckKeys.GroupAudio,
                    Checks = outcomes.Select(o => new KioskSelfTestCheckView { Key = SelfTestCheckKeys.AudioDevice, Outcome = o }).ToList()
                }
            ]
        };
    }

    [TestMethod]
    public void Summary_CountsProblemsAndWarnings()
    {
        Assert.AreEqual("Everything passed", KioskSelfTestDisplay.Summary(Run(outcomes: [SelfTestOutcome.Pass, SelfTestOutcome.Skipped, SelfTestOutcome.NotConfigured])));
        Assert.AreEqual("1 problem", KioskSelfTestDisplay.Summary(Run(outcomes: [SelfTestOutcome.Pass, SelfTestOutcome.Fail])));
        Assert.AreEqual("2 problems and 1 thing to check", KioskSelfTestDisplay.Summary(Run(outcomes: [SelfTestOutcome.Fail, SelfTestOutcome.Fail, SelfTestOutcome.Warn])));
        Assert.AreEqual("2 things to check", KioskSelfTestDisplay.Summary(Run(outcomes: [SelfTestOutcome.Warn, SelfTestOutcome.Warn])));
        Assert.IsNull(KioskSelfTestDisplay.Summary(Run(ClientSelfTestStatus.TimedOut)), "No checklist, so the run's error is shown instead");
    }

    [TestMethod]
    public void Tone_FollowsTheWorstOutcome()
    {
        Assert.AreEqual(LyTone.Success, KioskSelfTestDisplay.Tone(Run(outcomes: [SelfTestOutcome.Pass, SelfTestOutcome.Skipped])));
        Assert.AreEqual(LyTone.Warning, KioskSelfTestDisplay.Tone(Run(outcomes: [SelfTestOutcome.Pass, SelfTestOutcome.Warn])));
        Assert.AreEqual(LyTone.Danger, KioskSelfTestDisplay.Tone(Run(outcomes: [SelfTestOutcome.Warn, SelfTestOutcome.Fail])));
        Assert.AreEqual(LyTone.Danger, KioskSelfTestDisplay.Tone(Run(ClientSelfTestStatus.KioskTooOld)));
        Assert.AreEqual(LyTone.Neutral, KioskSelfTestDisplay.Tone(Run(ClientSelfTestStatus.Skipped)));
    }

    [TestMethod]
    public void ShortResult_ExplainsRunsWithoutAChecklist()
    {
        Assert.AreEqual("Kiosk didn't reply", KioskSelfTestDisplay.ShortResult(Run(ClientSelfTestStatus.TimedOut)));
        Assert.AreEqual("Kiosk needs updating", KioskSelfTestDisplay.ShortResult(Run(ClientSelfTestStatus.KioskTooOld)));
        Assert.AreEqual("Didn't finish", KioskSelfTestDisplay.ShortResult(Run(ClientSelfTestStatus.Failed)));
    }

    [TestMethod]
    public void RequestedBy_HasAPlaceholderOnceTheAccountIsErased()
    {
        Assert.AreEqual("Ada Min", KioskSelfTestDisplay.RequestedBy(new KioskSelfTestRunView { RequestedByName = "Ada Min" }));
        Assert.AreEqual("a former member of staff", KioskSelfTestDisplay.RequestedBy(new KioskSelfTestRunView()));
    }

    [TestMethod]
    public void AskSomeoneNearby_OnlyForThingsTheKioskCantSeeOrHear()
    {
        Assert.IsNotNull(KioskSelfTestDisplay.AskSomeoneNearby(new KioskSelfTestCheckView { Key = SelfTestCheckKeys.AudioTone, Outcome = SelfTestOutcome.Pass }));
        Assert.IsNotNull(KioskSelfTestDisplay.AskSomeoneNearby(new KioskSelfTestCheckView { Key = SelfTestCheckKeys.DmxFlash, Outcome = SelfTestOutcome.Pass }));
        Assert.IsNull(KioskSelfTestDisplay.AskSomeoneNearby(new KioskSelfTestCheckView { Key = SelfTestCheckKeys.AudioTone, Outcome = SelfTestOutcome.Skipped }));
        Assert.IsNull(KioskSelfTestDisplay.AskSomeoneNearby(new KioskSelfTestCheckView { Key = SelfTestCheckKeys.DmxPort, Outcome = SelfTestOutcome.Pass }));
    }

    [TestMethod]
    public void HealthLine()
    {
        Assert.AreEqual("No self-test has been run on this kiosk.", KioskSelfTestDisplay.HealthLine(null, Now));
        Assert.AreEqual("Last self-test 2 days ago: 1 problem.", KioskSelfTestDisplay.HealthLine(Run(outcomes: [SelfTestOutcome.Fail]), Now));
        Assert.AreEqual("Last self-test 2 days ago: kiosk didn't reply.", KioskSelfTestDisplay.HealthLine(Run(ClientSelfTestStatus.TimedOut), Now));
    }

    [TestMethod]
    public void OutcomeLabelsAndClasses_CoverEveryOutcome()
    {
        foreach (SelfTestOutcome outcome in Enum.GetValues<SelfTestOutcome>())
        {
            Assert.AreNotEqual("Unknown", KioskSelfTestDisplay.OutcomeLabel(outcome));
            StringAssert.StartsWith(KioskSelfTestDisplay.OutcomeClass(outcome), "self-test-check-");
            Assert.IsTrue(LyIcons.Paths.ContainsKey(KioskSelfTestDisplay.OutcomeIcon(outcome)), $"No icon for {outcome}");
        }
    }

    private static KioskSelfTestRunView Picked(SelfTestParts parts)
    {
        KioskSelfTestRunView run = Run();
        run.Parts = parts;
        return run;
    }

    [TestMethod]
    public void RowDetail_SaysWhatWentWrong_ElseWhatWasTested()
    {
        KioskSelfTestRunView failed = Picked(SelfTestParts.Speakers | SelfTestParts.Camera);
        failed.Groups =
            [
                new KioskSelfTestGroupView { Group = SelfTestCheckKeys.GroupAudio, Checks = [new() { Key = SelfTestCheckKeys.AudioDefault, Outcome = SelfTestOutcome.Warn, Code = SelfTestCodes.NotDefault }] },
                new KioskSelfTestGroupView { Group = SelfTestCheckKeys.GroupCamera, Checks = [new() { Key = SelfTestCheckKeys.CameraPicture, Outcome = SelfTestOutcome.Fail, Code = SelfTestCodes.NoPicture }] }
            ];
        KioskSelfTestRunView skipped = Run(ClientSelfTestStatus.Skipped);
        skipped.Error = "The kiosk was offline";

        Assert.AreEqual("Camera: no picture", KioskSelfTestDisplay.RowDetail(failed));
        Assert.AreEqual(SelfTestCheckKeys.GroupCamera, KioskSelfTestDisplay.WorstFirst(failed).First().Group);
        Assert.AreEqual("The kiosk was offline", KioskSelfTestDisplay.RowDetail(skipped));
        Assert.AreEqual("Speakers and lights, with the beep", KioskSelfTestDisplay.RowDetail(Picked(SelfTestParts.Speakers | SelfTestParts.Lights | SelfTestParts.Beep)));
        Assert.AreEqual("4 things tested", KioskSelfTestDisplay.RowDetail(Picked(SelfTestParts.Speakers | SelfTestParts.Lights | SelfTestParts.Shows | SelfTestParts.Screens)));
        Assert.AreEqual("Speakers", KioskSelfTestDisplay.RowDetail(Run(outcomes: SelfTestOutcome.Pass)), "One from before anything could be picked");
    }

    [TestMethod]
    public void NotPicked_ListsTheBeepAndFlash_OfPartsThatWereTested()
    {
        Assert.AreEqual("Not picked for this test: the beep, the light flash", KioskSelfTestDisplay.NotPicked(Picked(SelfTestParts.Speakers | SelfTestParts.Lights)));
        Assert.IsNull(KioskSelfTestDisplay.NotPicked(Picked(SelfTestParts.Shows)));
        Assert.IsNull(KioskSelfTestDisplay.NotPicked(Run()));
    }

    [TestMethod]
    public void When_AndRestartLabel_AreInTheVenuesWords()
    {
        DateTime now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
        Assert.AreEqual("Today, 04:05", KioskSelfTestDisplay.When(new DateTime(2026, 12, 28, 4, 5, 0, DateTimeKind.Utc), now));
        Assert.AreEqual("Yesterday, 04:05", KioskSelfTestDisplay.When(new DateTime(2026, 12, 27, 4, 5, 0, DateTimeKind.Utc), now));
        Assert.AreEqual("Saturday 26 December, 15:20", KioskSelfTestDisplay.When(new DateTime(2026, 12, 26, 15, 20, 0, DateTimeKind.Utc), now));

        KioskSettingsValues daily = new() { AutoRestart = true, RestartEvery = "1", RestartUnit = RestartIntervalUnit.Day, RestartTime = new TimeOnly(4, 0) };
        Assert.AreEqual("Every day at 04:00", KioskSelfTestDisplay.RestartLabel(daily));
        Assert.AreEqual("Every 2 weeks at 04:00", KioskSelfTestDisplay.RestartLabel(daily with { RestartEvery = "2", RestartUnit = RestartIntervalUnit.Week }));
        Assert.AreEqual("No restart is scheduled", KioskSelfTestDisplay.RestartLabel(daily with { AutoRestart = false }));
    }
}
