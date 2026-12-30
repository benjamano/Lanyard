#nullable enable

using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.OperationsAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Automation;

/// <summary>
/// Automation fired by a packet replay (with "Run automation rules" on) really runs, but is logged
/// as a test run: it never counts as the rule's last run, raises no Operations alert and doesn't
/// move the dashboard widget.
/// </summary>
[TestClass]
public class AutomationEngineReplayTagTests
{
    private static readonly AutomationRunTag Tag = new("admin-1", "Sam Admin");

    private sealed record Setup(DbContextOptions<ApplicationDbContext> Options, AutomationEngineService Engine, RecordingOperationsAlertWriter Alerts, Guid ClientId);

    private static async Task<Setup> BuildAsync(bool actionFails = false, GameStatus triggerOn = GameStatus.InGame)
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        Guid clientId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.AppSettings.Add(new AppSetting { Id = Guid.NewGuid(), CompanyId = 4, Key = "AutomationEngine.Enabled", Value = "true", CreateDate = DateTime.UtcNow });
            ctx.Clients.Add(new Client { Id = clientId, CompanyId = 4, Name = "Arena PC", LocationId = 7 });
            ctx.AutomationRules.Add(new AutomationRule
            {
                Id = Guid.NewGuid(),
                CompanyId = 4,
                Name = "Lights up",
                TriggerClientId = clientId,
                TriggerEvent = triggerOn,
                IsActive = true,
                IsEnabled = true,
                CreateDate = DateTime.UtcNow,
                Actions = [new AutomationRuleAction { Id = Guid.NewGuid(), ActionType = RecordingActionExecutor.TestActionType, ParametersJson = "{}", IsActive = true }]
            });
            await ctx.SaveChangesAsync();
        }

        RecordingOperationsAlertWriter alerts = new();
        AutomationEngineService engine = new(new SystemDbContextFactory(options), [new RecordingActionExecutor(_ => actionFails ? (false, (string?)"DMX offline") : (true, (string?)null))],
            new LaserGameStatusStore(), alerts, TimeProvider.System, NullLogger<AutomationEngineService>.Instance, new NoPartiesSchedule());

        return new Setup(options, engine, alerts, clientId);
    }

    private static async Task<AutomationRuleExecution> SingleExecutionAsync(Setup setup)
    {
        await using ApplicationDbContext ctx = new(setup.Options);
        return await ctx.AutomationRuleExecutions.SingleAsync();
    }

    [TestMethod]
    public async Task ATaggedTransition_RunsTheRule_LoggedAsATestByTheAdmin()
    {
        Setup setup = await BuildAsync();
        int executedEvents = 0;
        setup.Engine.OnRuleExecuted += (_, _, _) => executedEvents++;

        await setup.Engine.ProcessTransitionAsync(new GameStatusTransitionEvent(setup.ClientId, GameStatus.NotStarted, GameStatus.InGame, Tag: Tag), CancellationToken.None);

        AutomationRuleExecution execution = await SingleExecutionAsync(setup);

        Assert.IsTrue(execution.OverallSuccess);
        Assert.IsTrue(execution.IsTestRun);
        Assert.AreEqual("admin-1", execution.TestRunByUserId);
        Assert.AreEqual("InGame (packet replay by Sam Admin)", execution.TriggerEvent);
        Assert.AreEqual(0, executedEvents, "A replay's run mustn't look like the rule fired for real.");
    }

    [TestMethod]
    public async Task AnUntaggedTransition_IsARealRun()
    {
        Setup setup = await BuildAsync();

        await setup.Engine.ProcessTransitionAsync(new GameStatusTransitionEvent(setup.ClientId, GameStatus.NotStarted, GameStatus.InGame), CancellationToken.None);

        AutomationRuleExecution execution = await SingleExecutionAsync(setup);

        Assert.IsFalse(execution.IsTestRun);
        Assert.AreEqual("InGame", execution.TriggerEvent);
    }

    [TestMethod]
    public async Task ATaggedRunThatFails_RaisesNoOperationsAlert()
    {
        Setup setup = await BuildAsync(actionFails: true);

        await setup.Engine.ProcessTransitionAsync(new GameStatusTransitionEvent(setup.ClientId, GameStatus.NotStarted, GameStatus.InGame, Tag: Tag), CancellationToken.None);

        Assert.IsFalse((await SingleExecutionAsync(setup)).OverallSuccess);
        Assert.IsEmpty(setup.Alerts.Raised);
    }

    [TestMethod]
    public async Task EnqueueTransition_CarriesTheTagOntoTheEventAndItsFinalSnapshot()
    {
        Setup setup = await BuildAsync();
        LaserGameStatusDTO status = new() { Status = GameStatus.NotStarted, PlayerScores = [new PlayerScoreDTO { GunId = 1, Score = 10, Team = Team.Red }] };

        setup.Engine.EnqueueTransition(setup.ClientId, GameStatus.InGame, tag: Tag);
        setup.Engine.EnqueueTransition(setup.ClientId, GameStatus.NotStarted, status, Tag);

        GameStatusTransitionEvent? ended = null;

        await foreach (GameStatusTransitionEvent ev in setup.Engine.Reader.ReadAllAsync().WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token))
        {
            if (ev.NewStatus == GameStatus.NotStarted)
            {
                ended = ev;
                break;
            }
        }

        Assert.AreEqual(Tag, ended?.Tag);
        Assert.AreEqual(Tag, ended?.FinalSnapshot?.Tag);
    }
}
