#nullable enable

namespace Lanyard.Application.Services;

/// <param name="CompanyId">The dashboard's company; a rule from any other is not found.</param>
/// <param name="Label">What the log gives as the trigger, such as "Button pressed by Sam Taylor".</param>
/// <param name="IsTap">By hand, where a quick second press is an accident.</param>
public sealed record AutomationButtonRunRequest(Guid RuleId, int CompanyId, string Label, bool IsTap = true);

public enum AutomationButtonOutcome
{
    Ran,
    /// <summary>At least one action didn't work.</summary>
    Failed,
    /// <summary>An "only if" condition wasn't met, so nothing ran.</summary>
    Skipped,
    DoublePress
}

public sealed record AutomationButtonRunResult(AutomationButtonOutcome Outcome, string? SkipReason = null);
