#nullable enable

using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Automation;

// A rule run by a dashboard button: a real run, unlike a test, that leaves the rule's own trigger alone.
public partial class AutomationEngineServiceTestRunTests
{
    private const string Pressed = "Button pressed by Sam Taylor";

    private static AutomationButtonRunRequest Press(Guid ruleId, int companyId = OwnCompany, bool isTap = false) => new(ruleId, companyId, Pressed, isTap);

    private static AutomationRuleCondition OnlyInAGame(Guid kioskId) => new()
    {
        Id = Guid.NewGuid(),
        ConditionType = AutomationConditionType.ClientGameStatus,
        ParametersJson = AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(kioskId, true)),
        IsActive = true
    };

    [TestMethod]
    [DataRow(AutomationTriggerType.ButtonPress)]
    [DataRow(AutomationTriggerType.GameStatusTransition)]
    public async Task Button_RunsTheRule_ForReal(AutomationTriggerType trigger)
    {
        Harness harness = await CreateHarnessAsync();
        AutomationRule rule = await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()], trigger);
        List<bool> ran = [];
        List<bool> running = [];
        harness.Engine.OnRuleExecuted += (_, _, ok) => ran.Add(ok);
        harness.Engine.OnButtonRunChanged += id => running.Add(harness.Engine.IsButtonRunInProgress(id));

        Result<AutomationButtonRunResult> result = await harness.Engine.RunFromButtonAsync(Press(rule.Id));

        Assert.AreEqual(AutomationButtonOutcome.Ran, result.Data?.Outcome, result.Error);
        Assert.HasCount(1, harness.Executor.ExecutedActionIds);
        CollectionAssert.AreEqual(new[] { true }, ran);
        CollectionAssert.AreEqual(new[] { true, false }, running);

        AutomationRuleExecution logged = (await GetExecutionsAsync(harness)).Single();
        Assert.AreEqual(Pressed, logged.TriggerEvent);
        Assert.IsFalse(logged.IsTestRun);
        Assert.IsTrue(logged.OverallSuccess);
    }

    [TestMethod]
    public async Task Button_AnActionThatFails_IsSaid_AndRaisesAnAlert()
    {
        Harness harness = await CreateHarnessAsync(behaviour: _ => (false, "The kiosk wasn't connected"));
        AutomationRule rule = await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()]);

        Assert.AreEqual(AutomationButtonOutcome.Failed, (await harness.Engine.RunFromButtonAsync(Press(rule.Id))).Data?.Outcome);
        Assert.HasCount(1, harness.Alerts.Raised);
    }

    [TestMethod]
    public async Task Button_AConditionThatIsntMet_StopsIt_AndSaysWhy()
    {
        Harness harness = await CreateHarnessAsync();
        Guid kiosk = await SeedKioskAsync(harness);
        AutomationRule rule = await SeedRuleAsync(harness, kiosk, [TestAction()], conditions: OnlyInAGame(kiosk));

        AutomationButtonRunResult? result = (await harness.Engine.RunFromButtonAsync(Press(rule.Id))).Data;

        Assert.AreEqual(AutomationButtonOutcome.Skipped, result?.Outcome);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result?.SkipReason));
        Assert.IsEmpty(harness.Executor.ExecutedActionIds);
        Assert.AreEqual(result?.SkipReason, (await GetExecutionsAsync(harness)).Single().SkipReason);
    }

    [TestMethod]
    [DataRow(true, false, true, OwnCompany)]
    [DataRow(true, true, false, OwnCompany)]
    [DataRow(false, true, true, OwnCompany)]
    [DataRow(true, true, true, OtherCompany)]
    public async Task Button_ARuleThatIsOff_Deleted_OrAnotherCompanys_DoesNothing(bool automationOn, bool ruleOn, bool exists, int companyId)
    {
        Harness harness = await CreateHarnessAsync(engineEnabled: automationOn);
        AutomationRule rule = await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()], isEnabled: ruleOn, isActive: exists);

        Assert.IsFalse((await harness.Engine.RunFromButtonAsync(Press(rule.Id, companyId))).IsSuccess);
        Assert.IsEmpty(harness.Executor.ExecutedActionIds);
        Assert.IsEmpty(await GetExecutionsAsync(harness));
    }

    [TestMethod]
    public async Task Button_PressedTwiceQuickly_RunsOnce()
    {
        Harness harness = await CreateHarnessAsync();
        AutomationRule rule = await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()]);

        await harness.Engine.RunFromButtonAsync(Press(rule.Id, isTap: true));

        Assert.AreEqual(AutomationButtonOutcome.DoublePress, (await harness.Engine.RunFromButtonAsync(Press(rule.Id, isTap: true))).Data?.Outcome);
        Assert.HasCount(1, harness.Executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task Button_PressedWhileItsRunning_DoesntRunItAgain()
    {
        Harness? harness = null;
        Guid ruleId = Guid.Empty;
        List<Result<AutomationButtonRunResult>> during = [];

        harness = await CreateHarnessAsync(behaviour: _ =>
        {
            // Both come back at once, as it's running.
            during.Add(harness!.Engine.RunFromButtonAsync(Press(ruleId, isTap: true)).GetAwaiter().GetResult());
            during.Add(harness.Engine.RunFromButtonAsync(Press(ruleId)).GetAwaiter().GetResult());
            return (true, null);
        });
        ruleId = (await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()])).Id;

        Assert.AreEqual(AutomationButtonOutcome.Ran, (await harness.Engine.RunFromButtonAsync(Press(ruleId))).Data?.Outcome);
        Assert.AreEqual(AutomationButtonOutcome.DoublePress, during[0].Data?.Outcome);
        Assert.IsFalse(during[1].IsSuccess);
        Assert.HasCount(1, harness.Executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task AButtonRule_NeverRunsByItself()
    {
        Harness harness = await CreateHarnessAsync();
        Guid kiosk = await SeedKioskAsync(harness);
        await SeedRuleAsync(harness, kiosk, [TestAction()], AutomationTriggerType.ButtonPress);

        await harness.Engine.ProcessTransitionAsync(new GameStatusTransitionEvent(kiosk, GameStatus.NotStarted, GameStatus.InGame), CancellationToken.None);
        await harness.Engine.ProcessScheduledRulesAsync(new DateTime(2026, 7, 15, 9, 0, 0), CancellationToken.None);
        await harness.Engine.ProcessIdleRulesAsync(SummerMorningUtc.AddDays(1), CancellationToken.None);

        Assert.IsEmpty(harness.Executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task Button_DoesNotStopAScheduledRuleFiringLater_EvenAfterARestart()
    {
        Harness harness = await CreateHarnessAsync();
        AutomationRule rule = await SeedRuleAsync(harness, await SeedKioskAsync(harness), [TestAction()], AutomationTriggerType.Scheduled);
        await harness.Engine.RunFromButtonAsync(Press(rule.Id));

        await using (ApplicationDbContext ctx = new(harness.Options))
        {
            ctx.AutomationRuleExecutions.Single().ExecutedAt = SummerMorningUtc;
            await ctx.SaveChangesAsync();
        }

        Harness restarted = await CreateHarnessAsync(options: harness.Options);
        await restarted.Engine.ProcessScheduledRulesAsync(new DateTime(2026, 7, 15, 9, 1, 0), CancellationToken.None);

        Assert.HasCount(1, restarted.Executor.ExecutedActionIds);
    }
}
