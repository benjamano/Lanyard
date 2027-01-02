#nullable enable

using Lanyard.Infrastructure.DTO;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Application.Services;

/// <summary>
/// What the app (pages, widgets, the hub and the rule service) uses of the automation engine.
/// </summary>
/// <remarks>
/// AutomationEngineService is one singleton registered under both its concrete type and this
/// interface. The hosted services keep the concrete type, because they drain its channels.
/// </remarks>
public interface IAutomationEngineService
{
    event Action<Guid, bool>? OnRuleEnabledChanged;

    /// <summary>Raised after any company's rules, or whether its automation is on, may have changed.</summary>
    event Action? OnRulesChanged;

    /// <summary>Raised after a rule's trigger fired and its actions ran. Never for a test run.</summary>
    event Action<Guid, DateTime, bool>? OnRuleExecuted;

    /// <summary>Call after saving a rule, a company's automation switch or opening hours, so the engine rereads them.</summary>
    void InvalidateRuleCache();
    void NotifyRuleEnabledChanged(Guid ruleId, bool isEnabled);
    /// <param name="tag">Set for a packet replay with automation on: what fires is logged as a test run.</param>
    void EnqueueTransition(Guid clientId, GameStatus newStatus, LaserGameStatusDTO? status = null, AutomationRunTag? tag = null);

    /// <param name="tag">Set for a packet replay with automation on: what fires is logged as a test run.</param>
    void EnqueueGameData(Guid clientId, LaserGameStatusDTO status, AutomationRunTag? tag = null);

    /// <summary>
    /// Runs an enabled rule's actions once, now, against its trigger kiosk, and logs the run as a
    /// test. Works while the company's automation switch is off. Doesn't affect when the rule next fires for real,
    /// raise Operations alerts or change the dashboard widget's last run.
    /// </summary>
    Task<Result<AutomationTestRunResult>> TestRunRuleAsync(AutomationTestRunRequest request, CancellationToken ct = default);

    /// <summary>Raised when a button starts a rule and when that run ends.</summary>
    event Action<Guid>? OnButtonRunChanged;

    bool IsButtonRunInProgress(Guid ruleId);

    /// <summary>
    /// Runs a rule once, now, because a dashboard button was pressed. A real run: the rule and the company's
    /// automation have to be on, its "only if" conditions apply, and it's logged and can raise an alert.
    /// A rule's own trigger still fires as it would have. <see cref="IAutomationButtonService"/> checks who pressed it.
    /// </summary>
    Task<Result<AutomationButtonRunResult>> RunFromButtonAsync(AutomationButtonRunRequest request);
}
