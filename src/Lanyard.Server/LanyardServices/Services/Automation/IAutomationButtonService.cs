#nullable enable

using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services;

/// <param name="Name">Null when the rule has been deleted.</param>
/// <param name="AutomationOn">The company's switch for all its rules.</param>
public sealed record RuleButton(string? Name, bool IsEnabled, bool AutomationOn);

/// <summary>Automation rules run by a dashboard button. The saved widget says which rule, never the press.</summary>
public interface IAutomationButtonService
{
    /// <summary>What to draw.</summary>
    /// <param name="companyId">The dashboard's company. Null for one that isn't saved yet.</param>
    Task<Result<RuleButton>> GetAsync(Guid ruleId, int? companyId);

    /// <summary>Whether a button, on any screen, is running it now.</summary>
    bool IsRunning(Guid ruleId);

    /// <summary>Called on any thread when the rule starts or stops running, or is switched on or off. Dispose to stop.</summary>
    IDisposable Watch(Guid ruleId, Action changed);

    /// <summary>For what to draw. <see cref="PressAsync"/> checks again.</summary>
    Task<bool> CanPressAsync(DashboardWidget widget, WidgetPress press);

    /// <summary>Runs the button's rule, and waits for it to finish.</summary>
    Task<Result<AutomationButtonRunResult>> PressAsync(WidgetPress press);
}
