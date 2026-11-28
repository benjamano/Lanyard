#nullable enable

namespace Lanyard.Application.Services;

/// <summary>
/// Marks automation that fired because of a packet replay an Admin started with "Run automation
/// rules" on, rather than a real game. Its runs are logged as test runs, the same way a rule's
/// Test button logs them: they never count as "the last time the rule ran", raise Operations
/// alerts or move the dashboard widget's last run.
/// </summary>
public sealed record AutomationRunTag(string UserId, string DisplayName)
{
    public string Describe(string triggerLabel) => $"{triggerLabel} (packet replay by {DisplayName})";
}
