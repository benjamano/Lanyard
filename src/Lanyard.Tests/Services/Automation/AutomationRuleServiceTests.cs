using Lanyard.Tests.TestUtilities;
#nullable enable

using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Automation;

[TestClass]
public class AutomationRuleServiceTests
{
    private const string EnabledSettingKey = "AutomationEngine.Enabled";

    private static DbContextOptions<ApplicationDbContext> GetInMemoryOptions()
    {
        return new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
    }

    private static ISystemDbContextFactory GetFactory(
        DbContextOptions<ApplicationDbContext> options)
    {
        Mock<ISystemDbContextFactory> factoryMock = new();

        factoryMock
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options));

        return factoryMock.Object;
    }

    // A real AutomationEngineService, not a mock. AutomationRuleService takes the concrete type and
    // InvalidateRuleCache is not virtual, so Moq cannot stand in for it or verify the call - and
    // AutomationEngineService has no parameterless constructor for Moq to use either.
    //
    // Asserting on the real thing is the better test anyway: the contract that matters is not "a
    // method was called", it is "the engine stops serving a stale rule set", which the
    // *_ShouldInvalidateRuleCache tests below check by running a transition afterwards.
    private static (AutomationRuleService Rules, AutomationEngineService Engine, RecordingActionExecutor Executor)
        GetService(DbContextOptions<ApplicationDbContext> options)
    {
        ISystemDbContextFactory factory = GetFactory(options);
        RecordingActionExecutor executor = new();

        AutomationEngineService engine = new(
            factory,
            [executor],
            new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());

        return (new AutomationRuleService(factory, engine), engine, executor);
    }

    private static async Task SeedEngineEnabledAsync(DbContextOptions<ApplicationDbContext> options)
    {
        await using ApplicationDbContext ctx = new(options);

        ctx.AppSettings.Add(new AppSetting
        {
            Id = Guid.NewGuid(),
            Key = EnabledSettingKey,
            Value = "true",
            CreateDate = DateTime.UtcNow
        });

        await ctx.SaveChangesAsync();
    }

    private static AutomationRule BuildRule(
        Guid triggerClientId,
        GameStatus triggerEvent = GameStatus.InGame,
        string name = "Test rule")
    {
        return new AutomationRule
        {
            Id = Guid.NewGuid(),
            Name = name,
            TriggerClientId = triggerClientId,
            TriggerEvent = triggerEvent,
            Actions =
            [
                new AutomationRuleAction
                {
                    Id = Guid.NewGuid(),
                    ActionType = RecordingActionExecutor.TestActionType,
                    ParametersJson = "{}",
                    SortOrder = 0,
                    IsActive = true
                }
            ]
        };
    }

    private static async Task SeedRuleDirectlyAsync(
        DbContextOptions<ApplicationDbContext> options, AutomationRule rule)
    {
        await using ApplicationDbContext ctx = new(options);

        rule.IsActive = true;
        rule.IsEnabled = true;
        rule.CreateDate = DateTime.UtcNow;

        ctx.AutomationRules.Add(rule);
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task CreateRuleAsync_ShouldAddRuleToDatabase()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Guid clientId = Guid.NewGuid();
        AutomationRule rule = BuildRule(clientId, name: "Lights up on game start");

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);

        AutomationRule saved = await ctx.AutomationRules
            .Include(r => r.Actions)
            .SingleAsync();

        Assert.AreEqual("Lights up on game start", saved.Name);
        Assert.AreEqual(clientId, saved.TriggerClientId);
        Assert.AreEqual(GameStatus.InGame, saved.TriggerEvent);
        Assert.HasCount(1, saved.Actions);

        // Set by the service rather than the caller, so a rule always arrives live.
        Assert.IsTrue(saved.IsActive);
        Assert.IsTrue(saved.IsEnabled);
        Assert.AreNotEqual(default, saved.CreateDate);
    }

    [TestMethod]
    public async Task CreateRuleAsync_ShouldInvalidateRuleCache()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        await SeedEngineEnabledAsync(options);

        (AutomationRuleService service, AutomationEngineService engine, RecordingActionExecutor executor) =
            GetService(options);

        Guid clientId = Guid.NewGuid();
        await SeedRuleDirectlyAsync(options, BuildRule(clientId));

        GameStatusTransitionEvent ev = new(clientId, GameStatus.NotStarted, GameStatus.InGame);

        // Builds the engine's rule cache.
        await engine.ProcessTransitionAsync(ev, CancellationToken.None);
        Assert.HasCount(1, executor.ExecutedActionIds);

        await service.CreateRuleAsync(await WithKioskAsync(options, BuildRule(clientId, name: "Second rule")));

        await engine.ProcessTransitionAsync(ev, CancellationToken.None);

        // 1 from the first pass + 2 from the second. Without the invalidation the engine would
        // still be serving its original one-rule cache and this would be 2 - which is the real
        // symptom: a rule you just created never fires until the process restarts.
        Assert.HasCount(
            3,
            executor.ExecutedActionIds,
            "A newly created rule should fire on the next transition without a restart.");
    }

    [TestMethod]
    public async Task GetRuleAsync_ShouldReturnRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid(), name: "Findable");
        await SeedRuleDirectlyAsync(options, rule);

        Result<AutomationRule?> result = await service.GetRuleAsync(rule.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNotNull(result.Data);
        Assert.AreEqual(rule.Id, result.Data.Id);
        Assert.AreEqual("Findable", result.Data.Name);
        Assert.HasCount(1, result.Data.Actions);
    }

    [TestMethod]
    public async Task GetRuleAsync_ShouldReturnNullWhenNotFound()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Result<AutomationRule?> result = await service.GetRuleAsync(Guid.NewGuid());

        // A missing rule is an empty success, not a failure - the caller distinguishes "no such
        // rule" from "the lookup broke" by IsSuccess.
        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNull(result.Data);
    }

    [TestMethod]
    public async Task GetRulesByTriggerAsync_ShouldReturnMatchingRules()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Guid clientId = Guid.NewGuid();

        await SeedRuleDirectlyAsync(options, BuildRule(clientId, GameStatus.InGame, "match"));
        // Same client, different trigger.
        await SeedRuleDirectlyAsync(options, BuildRule(clientId, GameStatus.NotStarted, "wrong event"));
        // Same trigger, different client.
        await SeedRuleDirectlyAsync(options, BuildRule(Guid.NewGuid(), GameStatus.InGame, "wrong client"));

        Result<IEnumerable<AutomationRule>> result =
            await service.GetRulesByTriggerAsync(clientId, GameStatus.InGame);

        Assert.IsTrue(result.IsSuccess, result.Error);

        List<AutomationRule> rules = result.Data!.ToList();

        Assert.HasCount(1, rules);
        Assert.AreEqual("match", rules[0].Name);
    }

    [TestMethod]
    public async Task GetRulesByTriggerAsync_ShouldNotReturnInactiveRules()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Guid clientId = Guid.NewGuid();

        AutomationRule softDeleted = BuildRule(clientId, name: "soft deleted");
        AutomationRule disabled = BuildRule(clientId, name: "disabled");

        await SeedRuleDirectlyAsync(options, softDeleted);
        await SeedRuleDirectlyAsync(options, disabled);

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.AutomationRules.FindAsync(softDeleted.Id))!.IsActive = false;
            (await ctx.AutomationRules.FindAsync(disabled.Id))!.IsEnabled = false;
            await ctx.SaveChangesAsync();
        }

        Result<IEnumerable<AutomationRule>> result =
            await service.GetRulesByTriggerAsync(clientId, GameStatus.InGame);

        Assert.IsTrue(result.IsSuccess, result.Error);

        // Both filters apply: IsActive is the soft-delete flag, IsEnabled is the user's on/off
        // toggle, and a rule needs both to be considered for a trigger.
        Assert.IsEmpty(result.Data!);
    }

    [TestMethod]
    public async Task CreateRuleAsync_KeepsARuleThatStartsSwitchedOff()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule off = BuildRule(Guid.NewGuid(), name: "Off");
        off.IsEnabled = false;
        AutomationRule on = BuildRule(Guid.NewGuid(), name: "On");

        Assert.IsTrue((await service.CreateRuleAsync(await WithKioskAsync(options, off))).IsSuccess);
        Assert.IsTrue((await service.CreateRuleAsync(await WithKioskAsync(options, on))).IsSuccess);

        Assert.IsFalse((await service.GetRuleAsync(off.Id)).Data!.IsEnabled);
        Assert.IsTrue((await service.GetRuleAsync(on.Id)).Data!.IsEnabled);
    }

    [TestMethod]
    public async Task UpdateRuleAsync_SwitchesTheRuleOnlyWhenAskedAndOnlyIfTheEditSaves()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, AutomationEngineService engine, _) = GetService(options);
        List<bool> announced = [];
        engine.OnRuleEnabledChanged += (_, isEnabled) => announced.Add(isEnabled);

        AutomationRule rule = await WithKioskAsync(options, BuildRule(Guid.NewGuid(), name: "Before"));
        await SeedRuleDirectlyAsync(options, rule);
        async Task<AutomationRule> StoredAsync() => (await service.GetRuleAsync(rule.Id)).Data!;

        AutomationRule edit = await StoredAsync();
        edit.IsEnabled = false;
        Assert.IsTrue((await service.UpdateRuleAsync(edit)).IsSuccess);
        Assert.IsTrue((await StoredAsync()).IsEnabled, "the edited copy's own switch is ignored");

        // An edit that's refused leaves the switch alone too.
        AutomationRule refused = await StoredAsync();
        refused.TriggerType = AutomationTriggerType.ClientIdle;
        refused.IdleThresholdMinutes = null;
        Assert.IsFalse((await service.UpdateRuleAsync(refused, isEnabled: false)).IsSuccess);
        Assert.IsTrue((await StoredAsync()).IsEnabled);
        Assert.IsEmpty(announced);

        Assert.IsTrue((await service.UpdateRuleAsync(await StoredAsync(), isEnabled: false)).IsSuccess);
        Assert.IsFalse((await StoredAsync()).IsEnabled);
        CollectionAssert.AreEqual(new[] { false }, announced);
    }

    [TestMethod]
    public async Task UpdateRuleAsync_ShouldUpdateRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid(), name: "Before");
        await SeedRuleDirectlyAsync(options, rule);

        AutomationRule toUpdate = (await service.GetRuleAsync(rule.Id)).Data!;
        toUpdate.Name = "After";
        toUpdate.TriggerEvent = GameStatus.GetReady;

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, toUpdate));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.AreEqual("After", saved.Name);
        Assert.AreEqual(GameStatus.GetReady, saved.TriggerEvent);
        Assert.IsNotNull(saved.LastUpdateDate);
    }

    [TestMethod]
    public async Task UpdateRuleAsync_ShouldInvalidateRuleCache()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        await SeedEngineEnabledAsync(options);

        (AutomationRuleService service, AutomationEngineService engine, RecordingActionExecutor executor) =
            GetService(options);

        Guid clientId = Guid.NewGuid();
        AutomationRule first = BuildRule(clientId);
        await SeedRuleDirectlyAsync(options, first);

        GameStatusTransitionEvent ev = new(clientId, GameStatus.NotStarted, GameStatus.InGame);

        await engine.ProcessTransitionAsync(ev, CancellationToken.None);
        Assert.HasCount(1, executor.ExecutedActionIds);

        // Added behind the engine's back so the cache is stale, then an unrelated update is what
        // has to clear it.
        await SeedRuleDirectlyAsync(options, BuildRule(clientId, name: "Added directly"));

        AutomationRule toUpdate = (await service.GetRuleAsync(first.Id)).Data!;
        toUpdate.Name = "Renamed";

        await service.UpdateRuleAsync(await WithKioskAsync(options, toUpdate));

        await engine.ProcessTransitionAsync(ev, CancellationToken.None);

        Assert.HasCount(
            3,
            executor.ExecutedActionIds,
            "Updating a rule should clear the engine's cache, so the second pass sees both rules.");
    }

    [TestMethod]
    public async Task DeleteRuleAsync_ShouldSoftDeleteRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        await SeedRuleDirectlyAsync(options, rule);

        Result<bool> result = await service.DeleteRuleAsync(rule.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsTrue(result.Data);

        await using ApplicationDbContext ctx = new(options);

        // Soft delete: the row survives so historical AutomationRuleExecutions still resolve to a
        // rule, it just stops being active.
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.IsFalse(saved.IsActive);
        Assert.IsNotNull(saved.LastUpdateDate);
    }

    [TestMethod]
    public async Task DeleteRuleAsync_ShouldReturnFailureWhenNotFound()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Result<bool> result = await service.DeleteRuleAsync(Guid.NewGuid());

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("Rule not found.", result.Error);
    }

    [TestMethod]
    public async Task DeleteRuleAsync_ShouldInvalidateRuleCache()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        await SeedEngineEnabledAsync(options);

        (AutomationRuleService service, AutomationEngineService engine, RecordingActionExecutor executor) =
            GetService(options);

        Guid clientId = Guid.NewGuid();
        AutomationRule rule = BuildRule(clientId);
        await SeedRuleDirectlyAsync(options, rule);

        GameStatusTransitionEvent ev = new(clientId, GameStatus.NotStarted, GameStatus.InGame);

        await engine.ProcessTransitionAsync(ev, CancellationToken.None);
        Assert.HasCount(1, executor.ExecutedActionIds);

        await service.DeleteRuleAsync(rule.Id);

        await engine.ProcessTransitionAsync(ev, CancellationToken.None);

        // A deleted rule that keeps firing is worse than one that never fires - it keeps driving
        // lights and music from a rule the user believes they removed.
        Assert.HasCount(
            1,
            executor.ExecutedActionIds,
            "A deleted rule must stop firing on the next transition, without a restart.");
    }

    [TestMethod]
    public async Task CreateRule_RejectsAnIdleRuleWithNoThreshold()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.ClientIdle;
        rule.IdleThresholdMinutes = null;

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess, "An idle rule with no threshold can never fire.");
        Assert.AreEqual("An idle rule needs an idle threshold in minutes.", result.Error);

        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual(0, await ctx.AutomationRules.CountAsync());
    }

    [TestMethod]
    public async Task CreateRule_RejectsAnIdleRuleWithANonPositiveThreshold()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.ClientIdle;
        rule.IdleThresholdMinutes = 0;

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("An idle rule's threshold must be greater than zero minutes.", result.Error);
    }

    [TestMethod]
    public async Task CreateRule_AcceptsAnIdleRuleWithAThreshold()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.ClientIdle;
        rule.IdleThresholdMinutes = 30;

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.AreEqual(AutomationTriggerType.ClientIdle, saved.TriggerType);
        Assert.AreEqual(30, saved.IdleThresholdMinutes);
    }

    [TestMethod]
    public async Task CreateRule_LeavesTransitionRulesUnaffectedByIdleValidation()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        // A transition rule has no threshold and must stay valid without one.
        AutomationRule rule = BuildRule(Guid.NewGuid());

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.AreEqual(AutomationTriggerType.GameStatusTransition, saved.TriggerType);
        Assert.IsNull(saved.IdleThresholdMinutes);
    }

    [TestMethod]
    public async Task UpdateRule_RejectsAnIdleRuleWithNoThreshold()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        Result<AutomationRule> createResult = await service.CreateRuleAsync(await WithKioskAsync(options, rule));
        Assert.IsTrue(createResult.IsSuccess, createResult.Error);

        rule.TriggerType = AutomationTriggerType.ClientIdle;
        rule.IdleThresholdMinutes = null;

        Result<AutomationRule> updateResult = await service.UpdateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(updateResult.IsSuccess);
        Assert.AreEqual("An idle rule needs an idle threshold in minutes.", updateResult.Error);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAScheduledRuleWithNoTimeOfDay()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.Scheduled;
        rule.ScheduledTimeOfDay = null;

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess, "A scheduled rule with no time of day can never fire.");
        Assert.AreEqual("A scheduled rule needs a time of day.", result.Error);

        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual(0, await ctx.AutomationRules.CountAsync());
    }

    [TestMethod]
    public async Task CreateRule_RejectsAScheduledRuleWithMalformedDaysOfWeek()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.Scheduled;
        rule.ScheduledTimeOfDay = new TimeOnly(9, 0);
        rule.ScheduledDaysOfWeek = "Monday";

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("A scheduled rule's days of week are not valid.", result.Error);
    }

    [TestMethod]
    public async Task CreateRule_AcceptsAScheduledRuleWithATimeAndNoDays()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.Scheduled;
        rule.ScheduledTimeOfDay = new TimeOnly(9, 0);
        rule.ScheduledDaysOfWeek = null;

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.AreEqual(AutomationTriggerType.Scheduled, saved.TriggerType);
        Assert.AreEqual(new TimeOnly(9, 0), saved.ScheduledTimeOfDay);
        Assert.IsNull(saved.ScheduledDaysOfWeek);
    }

    [TestMethod]
    public async Task CreateRule_AcceptsAScheduledRuleWithSpecificDays()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.TriggerType = AutomationTriggerType.Scheduled;
        rule.ScheduledTimeOfDay = new TimeOnly(9, 0);
        rule.ScheduledDaysOfWeek = "1,2,3,4,5";

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();

        Assert.AreEqual("1,2,3,4,5", saved.ScheduledDaysOfWeek);
    }

    [TestMethod]
    public async Task UpdateRule_RejectsAScheduledRuleWithNoTimeOfDay()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        Result<AutomationRule> createResult = await service.CreateRuleAsync(await WithKioskAsync(options, rule));
        Assert.IsTrue(createResult.IsSuccess, createResult.Error);

        rule.TriggerType = AutomationTriggerType.Scheduled;
        rule.ScheduledTimeOfDay = null;

        Result<AutomationRule> updateResult = await service.UpdateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(updateResult.IsSuccess);
        Assert.AreEqual("A scheduled rule needs a time of day.", updateResult.Error);
    }

    [TestMethod]
    public async Task CreateRule_LeavesIdleAndTransitionRulesUnaffectedByScheduleValidation()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule idleRule = BuildRule(Guid.NewGuid(), name: "Idle rule");
        idleRule.TriggerType = AutomationTriggerType.ClientIdle;
        idleRule.IdleThresholdMinutes = 30;

        AutomationRule transitionRule = BuildRule(Guid.NewGuid(), name: "Transition rule");

        Result<AutomationRule> idleResult = await service.CreateRuleAsync(await WithKioskAsync(options, idleRule));
        Result<AutomationRule> transitionResult = await service.CreateRuleAsync(await WithKioskAsync(options, transitionRule));

        Assert.IsTrue(idleResult.IsSuccess, idleResult.Error);
        Assert.IsTrue(transitionResult.IsSuccess, transitionResult.Error);
    }

    private static AutomationRuleCondition BuildCondition(AutomationConditionType type, string parametersJson)
    {
        return new AutomationRuleCondition
        {
            Id = Guid.NewGuid(),
            ConditionType = type,
            ParametersJson = parametersJson,
            IsActive = true
        };
    }

    private static AutomationRuleCondition EveningWindow()
    {
        return BuildCondition(
            AutomationConditionType.TimeWindow,
            AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(18, 0), new TimeOnly(22, 0))));
    }

    // Rules are only saved for a kiosk that exists in the rule's company, so the tests that aren't
    // about kiosks seed the rule's trigger kiosk first (in company 1, the tenant the scoped tests use).
    private static async Task<AutomationRule> WithKioskAsync(DbContextOptions<ApplicationDbContext> options, AutomationRule rule)
    {
        await using ApplicationDbContext ctx = new(options);

        if (!await ctx.Clients.IgnoreQueryFilters().AnyAsync(c => c.Id == rule.TriggerClientId))
        {
            ctx.Clients.Add(new Client { Id = rule.TriggerClientId, CompanyId = 1, Name = "Trigger kiosk", CreateDate = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        return rule;
    }

    private static async Task<Guid> SeedKioskAsync(DbContextOptions<ApplicationDbContext> options, int companyId)
    {
        await using ApplicationDbContext ctx = new(options);

        Client client = new() { Id = Guid.NewGuid(), CompanyId = companyId, Name = $"Kiosk {companyId}", CreateDate = DateTime.UtcNow };
        ctx.Clients.Add(client);
        await ctx.SaveChangesAsync();

        return client.Id;
    }

    [TestMethod]
    public async Task CreateRule_SavesItsConditions()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Conditions = [EveningWindow()];

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsTrue(result.IsSuccess, result.Error);

        AutomationRule saved = (await service.GetRuleAsync(rule.Id)).Data!;
        Assert.HasCount(1, saved.Conditions);
        Assert.AreEqual(AutomationConditionType.TimeWindow, saved.Conditions[0].ConditionType);
    }

    [TestMethod]
    public async Task CreateRule_RejectsATimeWindowThatStartsAndEndsTogether()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Conditions =
        [
            BuildCondition(
                AutomationConditionType.TimeWindow,
                AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(9, 0), new TimeOnly(9, 0))))
        ];

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("A time window's start and end can't be the same time.", result.Error);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAKioskConditionForAKioskThatDoesNotExist()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Conditions =
        [
            BuildCondition(
                AutomationConditionType.ClientGameStatus,
                AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(Guid.NewGuid(), true)))
        ];

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, rule));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("A game status condition refers to a kiosk that doesn't exist.", result.Error);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAKioskConditionForAnotherCompanysKiosk()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid ownKioskId = await SeedKioskAsync(options, companyId: 1);
        Guid otherKioskId = await SeedKioskAsync(options, companyId: 2);

        // A signed-in user of company 1: the same tenant-filtered factory the app gives the service.
        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(1)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        AutomationRule foreign = BuildRule(ownKioskId);
        foreign.Conditions =
        [
            BuildCondition(
                AutomationConditionType.ClientGameStatus,
                AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(otherKioskId, true)))
        ];

        AutomationRule own = BuildRule(ownKioskId);
        own.Conditions =
        [
            BuildCondition(
                AutomationConditionType.ClientGameStatus,
                AutomationConditionParameters.Serialize(new ClientGameStatusConditionParameters(ownKioskId, true)))
        ];

        Result<AutomationRule> foreignResult = await service.CreateRuleAsync(await WithKioskAsync(options, foreign));
        Result<AutomationRule> ownResult = await service.CreateRuleAsync(await WithKioskAsync(options, own));

        Assert.IsFalse(foreignResult.IsSuccess, "Another company's kiosk must look like it doesn't exist.");
        Assert.IsTrue(ownResult.IsSuccess, ownResult.Error);
    }

    private static AutomationRuleAction DmxAction(Guid clientId, Guid sceneId) => new()
    {
        Id = Guid.NewGuid(),
        ActionType = AutomationActionTypes.DmxSceneControl,
        ParametersJson = $"{{\"TargetClientId\":\"{clientId}\",\"Operation\":\"StartScene\",\"SceneId\":\"{sceneId}\"}}",
        SortOrder = 1,
        IsActive = true
    };

    private static async Task<Guid> SeedDmxSceneAsync(DbContextOptions<ApplicationDbContext> options, Guid clientId, int companyId)
    {
        await using ApplicationDbContext ctx = new(options);

        Lanyard.Infrastructure.Models.Dmx.DmxScene scene = new() { Id = Guid.NewGuid(), CompanyId = companyId, ClientId = clientId, Name = "Scene", IsActive = true, CreateByUserId = "seed" };
        ctx.DmxScenes.Add(scene);
        await ctx.SaveChangesAsync();

        return scene.Id;
    }

    [TestMethod]
    public async Task CreateRule_RejectsADmxActionAimedAtAnotherCompanysKioskOrScene()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid ownKioskId = await SeedKioskAsync(options, companyId: 1);
        Guid otherKioskId = await SeedKioskAsync(options, companyId: 2);
        Guid ownSceneId = await SeedDmxSceneAsync(options, ownKioskId, 1);
        Guid otherSceneId = await SeedDmxSceneAsync(options, otherKioskId, 2);

        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(1)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        AutomationRule foreignKiosk = BuildRule(ownKioskId);
        foreignKiosk.Actions.Add(DmxAction(otherKioskId, otherSceneId));

        AutomationRule sceneOnWrongKiosk = BuildRule(ownKioskId);
        sceneOnWrongKiosk.Actions.Add(DmxAction(ownKioskId, otherSceneId));

        AutomationRule own = BuildRule(ownKioskId);
        own.Actions.Add(DmxAction(ownKioskId, ownSceneId));

        Result<AutomationRule> foreignKioskResult = await service.CreateRuleAsync(foreignKiosk);
        Result<AutomationRule> wrongSceneResult = await service.CreateRuleAsync(sceneOnWrongKiosk);
        Result<AutomationRule> ownResult = await service.CreateRuleAsync(own);

        Assert.AreEqual("A DMX action refers to a kiosk that doesn't exist.", foreignKioskResult.Error);
        Assert.AreEqual("A DMX action refers to a scene that isn't on its kiosk.", wrongSceneResult.Error);
        Assert.IsTrue(ownResult.IsSuccess, ownResult.Error);
    }

    private static AutomationRuleService TenantService(DbContextOptions<ApplicationDbContext> options, int companyId)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(companyId)));

        AutomationEngineService engine = new(
            GetFactory(options),
            [],
            new LaserGameStatusStore(),
            new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(),
            TimeProvider.System,
            NullLogger<AutomationEngineService>.Instance,
            new NoPartiesSchedule());

        return new AutomationRuleService(tenantFactory.Object, engine);
    }

    private static AutomationRuleAction ActionOf(string actionType, string parametersJson) => new()
    {
        Id = Guid.NewGuid(),
        ActionType = actionType,
        ParametersJson = parametersJson,
        SortOrder = 1,
        IsActive = true
    };

    [TestMethod]
    public async Task CreateRule_RejectsMusicProjectionAndAudioActionsAimedAtAnotherCompanysKiosk()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid ownKioskId = await SeedKioskAsync(options, companyId: 1);
        Guid otherKioskId = await SeedKioskAsync(options, companyId: 2);
        AutomationRuleService service = TenantService(options, 1);

        (string Type, string Json, string Error)[] cases =
        [
            (AutomationActionTypes.MusicControl, $"{{\"TargetClientId\":\"{otherKioskId}\",\"Operation\":\"Pause\"}}", "A music action refers to a kiosk that doesn't exist."),
            (AutomationActionTypes.StopProjectionProgram, $"{{\"TargetClientId\":\"{otherKioskId}\"}}", "A projection action refers to a kiosk that doesn't exist."),
            (AutomationActionTypes.PlayAudioClip, $"{{\"TargetClientId\":\"{otherKioskId}\",\"AudioClipId\":\"{Guid.NewGuid()}\"}}", "An audio clip action refers to a kiosk that doesn't exist.")
        ];

        foreach ((string type, string json, string error) in cases)
        {
            AutomationRule rule = BuildRule(ownKioskId);
            rule.Actions.Add(ActionOf(type, json));

            Result<AutomationRule> result = await service.CreateRuleAsync(rule);

            Assert.AreEqual(error, result.Error, type);
        }
    }

    [TestMethod]
    public async Task CreateRule_RejectsAnotherCompanysPlaylistProgramOrClip_AndAcceptsItsOwn()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);
        Guid ownPlaylist = Guid.NewGuid(), otherPlaylist = Guid.NewGuid();
        Guid ownProgram = Guid.NewGuid(), otherProgram = Guid.NewGuid();
        Guid ownClip = Guid.NewGuid(), otherClip = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Playlists.AddRange(
                new Playlist { Id = ownPlaylist, CompanyId = 1, Name = "Ours", CreateDate = DateTime.UtcNow },
                new Playlist { Id = otherPlaylist, CompanyId = 2, Name = "Theirs", CreateDate = DateTime.UtcNow });
            ctx.ProjectionPrograms.AddRange(
                new ProjectionProgram { Id = ownProgram, CompanyId = 1, Name = "Ours" },
                new ProjectionProgram { Id = otherProgram, CompanyId = 2, Name = "Theirs" });
            ctx.AudioClips.AddRange(
                new AudioClip { Id = ownClip, CompanyId = 1, Name = "Ours" },
                new AudioClip { Id = otherClip, CompanyId = 2, Name = "Theirs" });
            await ctx.SaveChangesAsync();
        }

        AutomationRuleService service = TenantService(options, 1);

        string Music(Guid playlist) => $"{{\"TargetClientId\":\"{kioskId}\",\"Operation\":\"Play\",\"PlaylistId\":\"{playlist}\"}}";
        string Program(Guid program) => $"{{\"TargetClientId\":\"{kioskId}\",\"Operation\":\"Start\",\"ProjectionProgramId\":\"{program}\"}}";
        string Clip(Guid clip) => $"{{\"TargetClientId\":\"{kioskId}\",\"AudioClipId\":\"{clip}\"}}";

        (string Type, string Json, string? Error)[] cases =
        [
            (AutomationActionTypes.MusicControl, Music(otherPlaylist), "A music action refers to a playlist that doesn't exist."),
            (AutomationActionTypes.ProjectionProgramControl, Program(otherProgram), "A projection action refers to a projection program that doesn't exist."),
            (AutomationActionTypes.StartProjectionProgram, Program(otherProgram), "A projection action refers to a projection program that doesn't exist."),
            (AutomationActionTypes.PlayAudioClip, Clip(otherClip), "An audio clip action refers to an audio clip that doesn't exist."),
            (AutomationActionTypes.MusicControl, Music(ownPlaylist), null),
            (AutomationActionTypes.ProjectionProgramControl, Program(ownProgram), null),
            (AutomationActionTypes.PlayAudioClip, Clip(ownClip), null)
        ];

        foreach ((string type, string json, string? error) in cases)
        {
            AutomationRule rule = BuildRule(kioskId);
            rule.Actions.Add(ActionOf(type, json));

            Result<AutomationRule> result = await service.CreateRuleAsync(rule);

            Assert.AreEqual(error, result.Error, $"{type}: {json}");
        }
    }

    [TestMethod]
    public async Task CreateRule_AllowsAnActionWhoseKioskHasntBeenChosenYet()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);
        AutomationRuleService service = TenantService(options, 1);

        AutomationRule rule = BuildRule(kioskId);
        rule.Actions.Add(ActionOf(AutomationActionTypes.MusicControl, "{\"TargetClientId\":\"00000000-0000-0000-0000-000000000000\",\"Operation\":\"Play\"}"));

        Result<AutomationRule> result = await service.CreateRuleAsync(rule);

        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    [TestMethod]
    public async Task UpdateRule_AddsAnActionAddedWhileEditing()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        await SeedRuleDirectlyAsync(options, rule);

        // What the dialog sends: the existing action plus a new one with a client-side Guid.
        AutomationRule edited = (await service.GetRuleAsync(rule.Id)).Data!;
        edited.Actions.Add(new AutomationRuleAction
        {
            Id = Guid.NewGuid(),
            ActionType = RecordingActionExecutor.TestActionType,
            ParametersJson = "{\"Second\":true}",
            SortOrder = 1,
            IsActive = true
        });

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, edited));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.HasCount(2, (await service.GetRuleAsync(rule.Id)).Data!.Actions);
    }

    [TestMethod]
    public async Task UpdateRule_SoftDeletesRemovedActionsAndConditions()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Actions.Add(new AutomationRuleAction
        {
            Id = Guid.NewGuid(),
            ActionType = RecordingActionExecutor.TestActionType,
            ParametersJson = "{}",
            SortOrder = 1,
            IsActive = true
        });
        rule.Conditions = [EveningWindow()];
        await SeedRuleDirectlyAsync(options, rule);

        AutomationRule edited = (await service.GetRuleAsync(rule.Id)).Data!;
        Guid keptActionId = edited.Actions.OrderBy(a => a.SortOrder).First().Id;
        edited.Actions = [edited.Actions.Single(a => a.Id == keptActionId)];
        edited.Conditions = [];

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, edited));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        List<AutomationRuleAction> actions = await ctx.AutomationRuleActions.ToListAsync();
        List<AutomationRuleCondition> conditions = await ctx.AutomationRuleConditions.ToListAsync();

        Assert.HasCount(2, actions, "Removed rows are soft-deleted, not hard-deleted.");
        Assert.IsTrue(actions.Single(a => a.Id == keptActionId).IsActive);
        Assert.IsFalse(actions.Single(a => a.Id != keptActionId).IsActive);
        Assert.IsFalse(conditions.Single().IsActive);
    }

    [TestMethod]
    public async Task UpdateRule_SavesAnEditedCondition()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Conditions = [EveningWindow()];
        await SeedRuleDirectlyAsync(options, rule);

        AutomationRule edited = (await service.GetRuleAsync(rule.Id)).Data!;
        string lateWindow = AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(22, 0), new TimeOnly(2, 0)));
        edited.Conditions[0].ParametersJson = lateWindow;

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, edited));

        Assert.IsTrue(result.IsSuccess, result.Error);

        AutomationRuleCondition saved = (await service.GetRuleAsync(rule.Id)).Data!.Conditions.Single();
        Assert.AreEqual(rule.Conditions[0].Id, saved.Id, "An edited condition keeps its row rather than being replaced.");
        Assert.AreEqual(lateWindow, saved.ParametersJson);
    }

    [TestMethod]
    public async Task UpdateRule_KeepsADisabledRuleDisabled()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        await SeedRuleDirectlyAsync(options, rule);
        await service.SetRuleEnabledAsync(rule.Id, false);

        // The dialog builds a fresh AutomationRule, whose IsEnabled defaults to true.
        AutomationRule edited = (await service.GetRuleAsync(rule.Id)).Data!;
        edited.IsEnabled = true;
        edited.Name = "Renamed";

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, edited));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsFalse((await service.GetRuleAsync(rule.Id)).Data!.IsEnabled, "Editing a rule must not switch it back on.");
    }

    [TestMethod]
    public async Task UpdateRule_FailsForARuleThatDoesNotExist()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, BuildRule(Guid.NewGuid())));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("Rule not found.", result.Error);
    }

    private static AutomationRuleCondition WhileOpen(int locationId)
    {
        return BuildCondition(
            AutomationConditionType.DuringOpeningHours,
            AutomationConditionParameters.Serialize(new OpeningHoursConditionParameters(locationId, true)));
    }

    private static async Task<int> SeedLocationAsync(DbContextOptions<ApplicationDbContext> options, int companyId, bool isActive = true)
    {
        await using ApplicationDbContext ctx = new(options);

        Location location = new() { CompanyId = companyId, Name = $"Location {companyId}", IsActive = isActive, CreateDate = DateTime.UtcNow, UpdateDate = DateTime.UtcNow };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();
        await TestFeatures.SwitchOnEverywhereAsync(ctx);

        return location.Id;
    }

    [TestMethod]
    public async Task CreateRule_RejectsAnOpeningHoursConditionForALocationThatDoesNotExist()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int deactivatedId = await SeedLocationAsync(options, companyId: 1, isActive: false);
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule missing = BuildRule(Guid.NewGuid());
        missing.Conditions = [WhileOpen(999)];
        AutomationRule deactivated = BuildRule(Guid.NewGuid());
        deactivated.Conditions = [WhileOpen(deactivatedId)];

        Result<AutomationRule> missingResult = await service.CreateRuleAsync(await WithKioskAsync(options, missing));
        Result<AutomationRule> deactivatedResult = await service.CreateRuleAsync(await WithKioskAsync(options, deactivated));

        Assert.AreEqual("An opening hours condition refers to a location that doesn't exist.", missingResult.Error);
        Assert.IsFalse(deactivatedResult.IsSuccess);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAnOpeningHoursConditionForAnotherCompanysLocation()
    {
        // Locations aren't tenant-filtered, so this is an explicit check rather than the filter.
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int ownLocationId = await SeedLocationAsync(options, companyId: 1);
        int otherLocationId = await SeedLocationAsync(options, companyId: 2);

        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(1)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        AutomationRule foreign = BuildRule(Guid.NewGuid());
        foreign.Conditions = [WhileOpen(otherLocationId)];
        AutomationRule own = BuildRule(Guid.NewGuid());
        own.Conditions = [WhileOpen(ownLocationId)];

        Result<AutomationRule> foreignResult = await service.CreateRuleAsync(await WithKioskAsync(options, foreign));
        Result<AutomationRule> ownResult = await service.CreateRuleAsync(await WithKioskAsync(options, own));

        Assert.IsFalse(foreignResult.IsSuccess);
        Assert.IsTrue(ownResult.IsSuccess, ownResult.Error);
    }

    [TestMethod]
    public async Task CreateRule_ValidatesTheGameDataTriggers()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule noSeconds = BuildRule(Guid.NewGuid());
        noSeconds.TriggerType = AutomationTriggerType.TimeRemainingBelow;

        AutomationRule noScope = BuildRule(Guid.NewGuid());
        noScope.TriggerType = AutomationTriggerType.ScoreThreshold;
        noScope.TriggerThreshold = 1000;

        AutomationRule good = BuildRule(Guid.NewGuid());
        good.TriggerType = AutomationTriggerType.ScoreThreshold;
        good.TriggerThreshold = 1000;
        good.TriggerScoreScope = AutomationScoreScope.Team;
        good.TriggerTeam = Team.Red;

        Assert.AreEqual("A time remaining rule needs a number of seconds greater than zero.", (await service.CreateRuleAsync(await WithKioskAsync(options, noSeconds))).Error);
        Assert.AreEqual("A score rule needs to say whose score counts.", (await service.CreateRuleAsync(await WithKioskAsync(options, noScope))).Error);

        Result<AutomationRule> goodResult = await service.CreateRuleAsync(await WithKioskAsync(options, good));
        Assert.IsTrue(goodResult.IsSuccess, goodResult.Error);
    }

    [TestMethod]
    public async Task UpdateRule_SavesTheGameDataTriggerFields()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = BuildRule(Guid.NewGuid());
        await SeedRuleDirectlyAsync(options, rule);

        AutomationRule edited = (await service.GetRuleAsync(rule.Id)).Data!;
        edited.TriggerType = AutomationTriggerType.TimeRemainingBelow;
        edited.TriggerThreshold = 45;

        Result<AutomationRule> result = await service.UpdateRuleAsync(await WithKioskAsync(options, edited));

        Assert.IsTrue(result.IsSuccess, result.Error);
        AutomationRule saved = (await service.GetRuleAsync(rule.Id)).Data!;
        Assert.AreEqual(AutomationTriggerType.TimeRemainingBelow, saved.TriggerType);
        Assert.AreEqual(45, saved.TriggerThreshold);
    }

    [TestMethod]
    public void TriggerType_ExistingValuesNeverMove()
    {
        // Stored as ints: every rule saved before these triggers must still mean the same thing.
        Assert.AreEqual(0, (int)AutomationTriggerType.GameStatusTransition);
        Assert.AreEqual(1, (int)AutomationTriggerType.ClientIdle);
        Assert.AreEqual(2, (int)AutomationTriggerType.Scheduled);
    }

    [TestMethod]
    public async Task CreateRule_RejectsATriggerKioskFromAnotherCompany()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid ownKioskId = await SeedKioskAsync(options, companyId: 1);
        Guid otherKioskId = await SeedKioskAsync(options, companyId: 2);

        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(1)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        Result<AutomationRule> foreignResult = await service.CreateRuleAsync(BuildRule(otherKioskId));
        Result<AutomationRule> missingResult = await service.CreateRuleAsync(BuildRule(Guid.NewGuid()));
        Result<AutomationRule> ownResult = await service.CreateRuleAsync(BuildRule(ownKioskId));

        Assert.AreEqual("The kiosk this rule is for doesn't exist.", foreignResult.Error, "Another company's kiosk must look like it doesn't exist.");
        Assert.IsFalse(missingResult.IsSuccess);
        Assert.IsTrue(ownResult.IsSuccess, ownResult.Error);
    }

    private static async Task<AutomationRule> SeedDuplicatableRuleAsync(DbContextOptions<ApplicationDbContext> options, string name = "Winner lights")
    {
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);

        AutomationRule rule = BuildRule(kioskId, name: name);
        rule.CompanyId = 1;
        rule.TriggerType = AutomationTriggerType.ScoreThreshold;
        rule.TriggerThreshold = 500;
        rule.TriggerScoreScope = AutomationScoreScope.Team;
        rule.TriggerTeam = Team.Red;
        rule.Actions.Add(new AutomationRuleAction
        {
            Id = Guid.NewGuid(),
            ActionType = RecordingActionExecutor.TestActionType,
            ParametersJson = "{\"Second\":true}",
            SortOrder = 1,
            IsActive = true
        });
        rule.Actions.Add(new AutomationRuleAction
        {
            Id = Guid.NewGuid(),
            ActionType = RecordingActionExecutor.TestActionType,
            ParametersJson = "{\"Removed\":true}",
            SortOrder = 2,
            IsActive = false
        });
        rule.Conditions =
        [
            BuildCondition(
                AutomationConditionType.TimeWindow,
                AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(9, 0), new TimeOnly(17, 0)))),
            new AutomationRuleCondition
            {
                Id = Guid.NewGuid(),
                ConditionType = AutomationConditionType.TimeWindow,
                ParametersJson = AutomationConditionParameters.Serialize(new TimeWindowConditionParameters(new TimeOnly(1, 0), new TimeOnly(2, 0))),
                IsActive = false
            }
        ];

        await SeedRuleDirectlyAsync(options, rule);

        return rule;
    }

    [TestMethod]
    public async Task DuplicateRule_CopiesTriggerConditionsAndActionsAsANewDisabledRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        AutomationRule source = await SeedDuplicatableRuleAsync(options);

        Result<AutomationRule> result = await service.DuplicateRuleAsync(source.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);

        AutomationRule copy = await ctx.AutomationRules
            .Include(r => r.Actions)
            .Include(r => r.Conditions)
            .SingleAsync(r => r.Id == result.Data!.Id);

        Assert.AreNotEqual(source.Id, copy.Id);
        Assert.AreEqual("Copy of Winner lights", copy.Name);
        Assert.IsFalse(copy.IsEnabled, "A copy must start switched off.");
        Assert.IsTrue(copy.IsActive);
        Assert.AreEqual(1, copy.CompanyId);
        Assert.AreEqual(source.TriggerClientId, copy.TriggerClientId);
        Assert.AreEqual(AutomationTriggerType.ScoreThreshold, copy.TriggerType);
        Assert.AreEqual(500, copy.TriggerThreshold);
        Assert.AreEqual(AutomationScoreScope.Team, copy.TriggerScoreScope);
        Assert.AreEqual(Team.Red, copy.TriggerTeam);

        // Only the live children come across, each as a new row.
        Assert.HasCount(2, copy.Actions);
        Assert.IsTrue(copy.Actions.All(a => a.IsActive));
        Assert.IsFalse(copy.Actions.Any(a => source.Actions.Any(s => s.Id == a.Id)));
        CollectionAssert.AreEqual(new[] { "{}", "{\"Second\":true}" }, copy.Actions.OrderBy(a => a.SortOrder).Select(a => a.ParametersJson).ToArray());

        Assert.HasCount(1, copy.Conditions);
        Assert.AreNotEqual(source.Conditions[0].Id, copy.Conditions[0].Id);
        Assert.AreEqual(source.Conditions[0].ParametersJson, copy.Conditions[0].ParametersJson);
    }

    [TestMethod]
    public async Task DuplicateRule_LeavesTheOriginalAsItWas()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        AutomationRule source = await SeedDuplicatableRuleAsync(options);

        await service.DuplicateRuleAsync(source.Id);

        await using ApplicationDbContext ctx = new(options);

        AutomationRule original = await ctx.AutomationRules
            .Include(r => r.Actions)
            .Include(r => r.Conditions)
            .SingleAsync(r => r.Id == source.Id);

        Assert.AreEqual("Winner lights", original.Name);
        Assert.IsTrue(original.IsEnabled);
        Assert.HasCount(3, original.Actions);
        Assert.HasCount(2, original.Conditions);
        Assert.AreEqual(2, await ctx.AutomationRules.CountAsync());
    }

    [TestMethod]
    public async Task DuplicateRule_NumbersASecondCopy()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        AutomationRule source = await SeedDuplicatableRuleAsync(options);

        Result<AutomationRule> first = await service.DuplicateRuleAsync(source.Id);
        Result<AutomationRule> second = await service.DuplicateRuleAsync(source.Id);
        Result<AutomationRule> third = await service.DuplicateRuleAsync(source.Id);

        Assert.AreEqual("Copy of Winner lights", first.Data!.Name);
        Assert.AreEqual("Copy of Winner lights (2)", second.Data!.Name);
        Assert.AreEqual("Copy of Winner lights (3)", third.Data!.Name);
    }

    [TestMethod]
    public async Task DuplicateRule_ReusesTheNameOfADeletedCopy()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        AutomationRule source = await SeedDuplicatableRuleAsync(options);

        Result<AutomationRule> first = await service.DuplicateRuleAsync(source.Id);
        await service.DeleteRuleAsync(first.Data!.Id);

        Result<AutomationRule> again = await service.DuplicateRuleAsync(source.Id);

        Assert.AreEqual("Copy of Winner lights", again.Data!.Name);
    }

    [TestMethod]
    public async Task DuplicateRule_FailsForADeletedOrMissingRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        AutomationRule source = await SeedDuplicatableRuleAsync(options);
        await service.DeleteRuleAsync(source.Id);

        Result<AutomationRule> deleted = await service.DuplicateRuleAsync(source.Id);
        Result<AutomationRule> missing = await service.DuplicateRuleAsync(Guid.NewGuid());

        Assert.AreEqual("Rule not found.", deleted.Error);
        Assert.AreEqual("Rule not found.", missing.Error);

        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual(1, await ctx.AutomationRules.CountAsync());
    }

    [TestMethod]
    public async Task DuplicateRule_CannotCopyAnotherCompanysRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        AutomationRule source = await SeedDuplicatableRuleAsync(options);

        // A signed-in user of company 2; the rule is company 1's.
        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(2)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        Result<AutomationRule> result = await service.DuplicateRuleAsync(source.Id);

        Assert.AreEqual("Rule not found.", result.Error);

        await using ApplicationDbContext ctx = new(options);
        Assert.AreEqual(1, await ctx.AutomationRules.IgnoreQueryFilters().CountAsync());
    }

    [TestMethod]
    public async Task DuplicateRule_FailsWhenTheRuleNoLongerPassesASave()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);
        Guid sceneId = await SeedDmxSceneAsync(options, kioskId, 1);

        AutomationRule source = BuildRule(kioskId);
        source.CompanyId = 1;
        source.Actions.Add(DmxAction(kioskId, sceneId));
        await SeedRuleDirectlyAsync(options, source);

        // The scene the action plays has been deleted since the rule was saved.
        await using (ApplicationDbContext ctx = new(options))
        {
            Lanyard.Infrastructure.Models.Dmx.DmxScene scene = await ctx.DmxScenes.SingleAsync(s => s.Id == sceneId);
            scene.IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Result<AutomationRule> result = await service.DuplicateRuleAsync(source.Id);

        Assert.AreEqual("A DMX action refers to a scene that isn't on its kiosk.", result.Error);

        await using ApplicationDbContext check = new(options);
        Assert.AreEqual(1, await check.AutomationRules.CountAsync());
    }

    [TestMethod]
    public async Task DuplicateRule_CopyDoesNotFireUntilSwitchedOn()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        await SeedEngineEnabledAsync(options);
        (AutomationRuleService service, AutomationEngineService engine, RecordingActionExecutor executor) = GetService(options);
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);

        AutomationRule source = BuildRule(kioskId);
        source.CompanyId = 1;
        await SeedRuleDirectlyAsync(options, source);

        // Warm the cache with the source only, so the copy has to arrive through invalidation.
        engine.EnqueueTransition(kioskId, GameStatus.InGame);
        await DrainAsync(engine);
        executor.ExecutedActionIds.Clear();

        Result<AutomationRule> copy = await service.DuplicateRuleAsync(source.Id);
        Assert.IsTrue(copy.IsSuccess, copy.Error);

        engine.EnqueueTransition(kioskId, GameStatus.NotStarted);
        engine.EnqueueTransition(kioskId, GameStatus.InGame);
        await DrainAsync(engine);

        CollectionAssert.AreEqual(new[] { source.Actions[0].Id }, executor.ExecutedActionIds, "Only the original runs while the copy is off.");

        await service.SetRuleEnabledAsync(copy.Data!.Id, true);
        executor.ExecutedActionIds.Clear();

        engine.EnqueueTransition(kioskId, GameStatus.NotStarted);
        engine.EnqueueTransition(kioskId, GameStatus.InGame);
        await DrainAsync(engine);

        Assert.HasCount(2, executor.ExecutedActionIds, "Once switched on, the copy runs too.");
        Assert.Contains(copy.Data!.Actions[0].Id, executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task GetRules_ListsOldestFirstSoACopyComesLast()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService service, _, _) = GetService(options);
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);

        AutomationRule zebra = BuildRule(kioskId, name: "Zebra");
        AutomationRule apple = BuildRule(kioskId, name: "Apple");
        await SeedRuleDirectlyAsync(options, zebra);
        await Task.Delay(5);
        await SeedRuleDirectlyAsync(options, apple);

        Result<AutomationRule> copy = await service.DuplicateRuleAsync(zebra.Id);
        Assert.IsTrue(copy.IsSuccess, copy.Error);

        Result<IEnumerable<AutomationRule>> rules = await service.GetRulesAsync();

        CollectionAssert.AreEqual(new[] { "Zebra", "Apple", "Copy of Zebra" }, rules.Data!.Select(r => r.Name).ToArray());
    }

    private sealed class FakeCurrentUser(string? userId) : Lanyard.Application.Services.Authentication.ICurrentUserAccessor
    {
        public Task<Result<string>> GetCurrentUserIdAsync() => Task.FromResult(userId == null
            ? Result<string>.Fail("User is not authenticated")
            : Result<string>.Ok(userId));
    }

    private static (AutomationRuleService Rules, RecordingActionExecutor Executor) TenantServiceWithUser(
        DbContextOptions<ApplicationDbContext> options, int companyId, string? userId)
    {
        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(companyId)));

        RecordingActionExecutor executor = new();
        AutomationEngineService engine = new(GetFactory(options), [executor], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new Lanyard.Tests.Services.Automation.NoPartiesSchedule());

        return (new AutomationRuleService(tenantFactory.Object, engine, new FakeCurrentUser(userId)), executor);
    }

    private static async Task<AutomationRule> SeedTestableRuleAsync(DbContextOptions<ApplicationDbContext> options)
    {
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);
        AutomationRule rule = BuildRule(kioskId, name: "Winner lights");
        rule.CompanyId = 1;
        await SeedRuleDirectlyAsync(options, rule);

        await using ApplicationDbContext ctx = new(options);
        ctx.Users.Add(new UserProfile { Id = "user-sam", UserName = "sam", FirstName = "Sam", LastName = "Taylor" });
        await ctx.SaveChangesAsync();

        return rule;
    }

    [TestMethod]
    public async Task TestRunRule_RunsAsTheSignedInUser()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        AutomationRule rule = await SeedTestableRuleAsync(options);
        (AutomationRuleService service, RecordingActionExecutor executor) = TenantServiceWithUser(options, 1, "user-sam");

        Result<AutomationTestRunResult> result = await service.TestRunRuleAsync(rule.Id, checkConditions: false);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.HasCount(1, executor.ExecutedActionIds);

        await using ApplicationDbContext ctx = new(options);
        AutomationRuleExecution execution = await ctx.AutomationRuleExecutions.SingleAsync();
        Assert.AreEqual("Manual test by Sam Taylor", execution.TriggerEvent);
        Assert.AreEqual("user-sam", execution.TestRunByUserId);
        Assert.IsTrue(execution.IsTestRun);
    }

    [TestMethod]
    public async Task TestRunRule_CannotTestAnotherCompanysRule()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        AutomationRule rule = await SeedTestableRuleAsync(options);
        (AutomationRuleService service, RecordingActionExecutor executor) = TenantServiceWithUser(options, 2, "user-sam");

        Result<AutomationTestRunResult> result = await service.TestRunRuleAsync(rule.Id, checkConditions: false);

        Assert.AreEqual("Rule not found.", result.Error);
        Assert.IsEmpty(executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task TestRunRule_NeedsASignedInUser()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        AutomationRule rule = await SeedTestableRuleAsync(options);
        (AutomationRuleService service, RecordingActionExecutor executor) = TenantServiceWithUser(options, 1, null);

        Result<AutomationTestRunResult> result = await service.TestRunRuleAsync(rule.Id, checkConditions: false);

        Assert.AreEqual("Only a signed-in user can test a rule.", result.Error);
        Assert.IsEmpty(executor.ExecutedActionIds);
    }

    [TestMethod]
    public async Task DescribeActions_NamesTheKioskAndScene_InOrder()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Guid kioskId = await SeedKioskAsync(options, companyId: 1);
        Guid sceneId = await SeedDmxSceneAsync(options, kioskId, 1);

        AutomationRule rule = BuildRule(kioskId);
        rule.CompanyId = 1;
        rule.Actions.Add(DmxAction(kioskId, sceneId));
        rule.Actions.Add(ActionOf(AutomationActionTypes.MusicControl, $"{{\"TargetClientId\":\"{kioskId}\",\"Operation\":\"Pause\"}}"));
        rule.Actions[2].SortOrder = 2;
        await SeedRuleDirectlyAsync(options, rule);

        (AutomationRuleService service, _) = TenantServiceWithUser(options, 1, "user-sam");

        Result<List<AutomationActionDescription>> result = await service.DescribeActionsAsync(rule.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);
        CollectionAssert.AreEqual(
            new[] { "TestAction", "Start lighting scene “Scene” on Kiosk 1", "Pause the music on Kiosk 1" },
            result.Data!.Select(d => d.Text).ToArray());
    }

    private static async Task DrainAsync(AutomationEngineService engine)
    {
        while (engine.Reader.TryRead(out GameStatusTransitionEvent? ev))
        {
            await engine.ProcessTransitionAsync(ev, CancellationToken.None);
        }
    }

    private static AutomationRule BuildPartyRule(int locationId, int lead = 10, string? room = null)
    {
        AutomationRule rule = BuildRule(Guid.NewGuid(), name: "Party rule");
        rule.TriggerType = AutomationTriggerType.PartyMilestone;
        rule.PartyLocationId = locationId;
        rule.PartyMilestone = PartyMilestone.LaserTag;
        rule.PartyLeadMinutes = lead;
        rule.PartyRoom = room;
        return rule;
    }

    [TestMethod]
    public async Task CreateRule_SavesAPartyRule_WithItsRoomTidied()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int locationId = await SeedLocationAsync(options, companyId: 1);
        (AutomationRuleService service, _, _) = GetService(options);

        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(locationId, room: "  Room   2 ")));

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();
        Assert.AreEqual(locationId, saved.PartyLocationId);
        Assert.AreEqual(PartyMilestone.LaserTag, saved.PartyMilestone);
        Assert.AreEqual(10, saved.PartyLeadMinutes);
        Assert.AreEqual("Room 2", saved.PartyRoom);
    }

    [TestMethod]
    public async Task CreateRule_RejectsBadPartySettings()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int locationId = await SeedLocationAsync(options, companyId: 1);
        (AutomationRuleService service, _, _) = GetService(options);

        Result<AutomationRule> tooEarly = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(locationId, lead: 121)));
        Result<AutomationRule> noLocation = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(999)));

        StringAssert.Contains(tooEarly.Error, "between 0 and 120");
        Assert.AreEqual("A party time rule refers to a location that doesn't exist.", noLocation.Error);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAPartyRuleForAnotherCompanysLocation()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int ownLocationId = await SeedLocationAsync(options, companyId: 1);
        int otherLocationId = await SeedLocationAsync(options, companyId: 2);

        Mock<IDbContextFactory<ApplicationDbContext>> tenantFactory = new();
        tenantFactory
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(1)));

        AutomationEngineService engine = new(GetFactory(options), [], new LaserGameStatusStore(), new Lanyard.Tests.Services.OperationsAlerts.RecordingOperationsAlertWriter(), TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new NoPartiesSchedule());
        AutomationRuleService service = new(tenantFactory.Object, engine);

        Result<AutomationRule> foreign = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(otherLocationId)));
        Result<AutomationRule> own = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(ownLocationId)));

        Assert.IsFalse(foreign.IsSuccess);
        Assert.IsTrue(own.IsSuccess, own.Error);
    }

    [TestMethod]
    public async Task CreateRule_RejectsAPartyRule_WhenPartiesIsSwitchedOff()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int locationId = await SeedLocationAsync(options, companyId: 1);

        await using (ApplicationDbContext ctx = new(options))
        {
            await TestFeatures.SwitchOffForCompanyAsync(ctx, 1, CompanyFeature.Parties);
            await ctx.SaveChangesAsync();
        }

        (AutomationRuleService service, _, _) = GetService(options);
        Result<AutomationRule> result = await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(locationId)));

        StringAssert.Contains(result.Error, "Parties is switched off");
    }

    [TestMethod]
    public async Task UpdateRule_ToAnotherTrigger_ClearsThePartyFields()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int locationId = await SeedLocationAsync(options, companyId: 1);
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = (await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(locationId, room: "Room 2")))).Data!;

        rule.TriggerType = AutomationTriggerType.GameStatusTransition;
        Result<AutomationRule> updated = await service.UpdateRuleAsync(rule);
        Assert.IsTrue(updated.IsSuccess, updated.Error);

        await using ApplicationDbContext ctx = new(options);
        AutomationRule saved = await ctx.AutomationRules.SingleAsync();
        Assert.IsNull(saved.PartyLocationId);
        Assert.IsNull(saved.PartyMilestone);
        Assert.IsNull(saved.PartyLeadMinutes);
        Assert.IsNull(saved.PartyRoom);
    }

    [TestMethod]
    public async Task DuplicateRule_CopiesThePartySettings()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        int locationId = await SeedLocationAsync(options, companyId: 1);
        (AutomationRuleService service, _, _) = GetService(options);

        AutomationRule rule = (await service.CreateRuleAsync(await WithKioskAsync(options, BuildPartyRule(locationId, lead: 15, room: "Room 2")))).Data!;
        Result<AutomationRule> copy = await service.DuplicateRuleAsync(rule.Id);

        Assert.IsTrue(copy.IsSuccess, copy.Error);
        Assert.AreEqual(locationId, copy.Data!.PartyLocationId);
        Assert.AreEqual(PartyMilestone.LaserTag, copy.Data.PartyMilestone);
        Assert.AreEqual(15, copy.Data.PartyLeadMinutes);
        Assert.AreEqual("Room 2", copy.Data.PartyRoom);
    }

    [TestMethod]
    public async Task SetRuleEnabled_On_HasTheKioskARulePlaysAClipOnDownloadItAhead()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (_, AutomationEngineService engine, _) = GetService(options);
        Mock<Lanyard.Application.Services.AudioClips.IAudioClipPlaybackService> playback = new();
        AutomationRuleService service = new(GetFactory(options), engine, null, playback.Object);

        Guid arena = Guid.NewGuid();
        AutomationRule rule = BuildRule(Guid.NewGuid());
        rule.Actions[0].ActionType = AutomationActionTypes.PlayAudioClip;
        rule.Actions[0].ParametersJson = $$"""{"TargetClientId":"{{arena}}","AudioClipId":"{{Guid.NewGuid()}}"}""";
        await SeedRuleDirectlyAsync(options, rule);

        await service.SetRuleEnabledAsync(rule.Id, false);
        playback.Verify(p => p.PrefetchClipsForKioskAsync(It.IsAny<Guid>()), Times.Never);

        await service.SetRuleEnabledAsync(rule.Id, true);
        playback.Verify(p => p.PrefetchClipsForKioskAsync(arena), Times.Once);
    }

    // One engine for the whole server, with a rule service for each company, as in the app.
    private static (AutomationRuleService First, AutomationRuleService Second, AutomationEngineService Engine, RecordingActionExecutor Executor)
        TwoCompanies(DbContextOptions<ApplicationDbContext> options)
    {
        (_, AutomationEngineService engine, RecordingActionExecutor executor) = GetService(options);

        AutomationRuleService ServiceFor(int companyId)
        {
            Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
            factory
                .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ApplicationDbContext(options, new FixedTenantProvider(companyId)));

            return new AutomationRuleService(factory.Object, engine);
        }

        return (ServiceFor(1), ServiceFor(2), engine, executor);
    }

    // A rule for each company that runs when a game starts on that company's own kiosk.
    private static async Task<AutomationRule> SeedCompanyRuleAsync(DbContextOptions<ApplicationDbContext> options, int companyId)
    {
        AutomationRule rule = BuildRule(await SeedKioskAsync(options, companyId));
        rule.CompanyId = companyId;
        await SeedRuleDirectlyAsync(options, rule);

        return rule;
    }

    private static Task StartGameAsync(AutomationEngineService engine, AutomationRule rule) =>
        engine.ProcessTransitionAsync(new GameStatusTransitionEvent(rule.TriggerClientId, GameStatus.NotStarted, GameStatus.InGame), CancellationToken.None);

    [TestMethod]
    public async Task SetEngineEnabled_OnlyAffectsTheCallersCompany()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService first, AutomationRuleService second, AutomationEngineService engine, RecordingActionExecutor executor) = TwoCompanies(options);
        AutomationRule firstRule = await SeedCompanyRuleAsync(options, 1);
        AutomationRule secondRule = await SeedCompanyRuleAsync(options, 2);

        Assert.IsTrue((await first.SetEngineEnabledAsync(true)).IsSuccess);
        Assert.IsTrue((await second.SetEngineEnabledAsync(true)).IsSuccess);
        await StartGameAsync(engine, firstRule);
        await StartGameAsync(engine, secondRule);
        CollectionAssert.AreEqual(new[] { firstRule.Actions[0].Id, secondRule.Actions[0].Id }, executor.ExecutedActionIds);

        executor.ExecutedActionIds.Clear();
        Assert.IsTrue((await second.SetEngineEnabledAsync(false)).IsSuccess);
        await StartGameAsync(engine, firstRule);
        await StartGameAsync(engine, secondRule);
        CollectionAssert.AreEqual(new[] { firstRule.Actions[0].Id }, executor.ExecutedActionIds, "Switching one company off must leave the other running.");

        executor.ExecutedActionIds.Clear();
        Assert.IsTrue((await first.SetEngineEnabledAsync(false)).IsSuccess);
        Assert.IsTrue((await second.SetEngineEnabledAsync(true)).IsSuccess);
        await StartGameAsync(engine, firstRule);
        await StartGameAsync(engine, secondRule);
        CollectionAssert.AreEqual(new[] { secondRule.Actions[0].Id }, executor.ExecutedActionIds, "Switching one company on must not switch the other on.");
    }

    // Two first saves at the same moment each add a row, and the engine reads "on" from either.
    [TestMethod]
    [DataRow("true", "false")]
    [DataRow("false", "true")]
    [DataRow("true", "true")]
    public async Task SetEngineEnabled_SavedTwiceOver_StillSwitchesOff(string firstRow, string secondRow)
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService first, AutomationRuleService second, AutomationEngineService engine, RecordingActionExecutor executor) = TwoCompanies(options);
        AutomationRule rule = await SeedCompanyRuleAsync(options, 1);
        await second.SetEngineEnabledAsync(true);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.AppSettings.AddRange(new[] { firstRow, secondRow }.Select(value =>
                new AppSetting { Id = Guid.NewGuid(), CompanyId = 1, Key = EnabledSettingKey, Value = value, CreateDate = DateTime.UtcNow }));
            await ctx.SaveChangesAsync();
        }

        Assert.IsTrue((await first.SetEngineEnabledAsync(false)).IsSuccess);
        await StartGameAsync(engine, rule);

        Assert.IsFalse((await first.GetEngineEnabledAsync()).Data);
        Assert.HasCount(0, executor.ExecutedActionIds);
        Assert.IsTrue((await second.GetEngineEnabledAsync()).Data, "The other company's switch is its own.");
    }

    // The engine used to read one company's setting at startup and use it for everyone.
    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 1)]
    public async Task AfterARestart_EachCompanyKeepsItsOwnSwitch(int onCompany, int offCompany)
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        (AutomationRuleService first, AutomationRuleService second, _, _) = TwoCompanies(options);
        await first.SetEngineEnabledAsync(onCompany == 1);
        await second.SetEngineEnabledAsync(onCompany == 2);
        AutomationRule onRule = await SeedCompanyRuleAsync(options, onCompany);
        AutomationRule offRule = await SeedCompanyRuleAsync(options, offCompany);
        AutomationRule neverSetRule = await SeedCompanyRuleAsync(options, 3);

        (_, AutomationEngineService restarted, RecordingActionExecutor executor) = GetService(options);
        await StartGameAsync(restarted, onRule);
        await StartGameAsync(restarted, offRule);
        await StartGameAsync(restarted, neverSetRule);

        CollectionAssert.AreEqual(new[] { onRule.Actions[0].Id }, executor.ExecutedActionIds);
    }
}
