using Lanyard.App.Components.Manager;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Components.Automation;

// "Run now (test)": says exactly what will happen, runs it if they agree, then says how each action
// went. Shared by the rules list and the rule page.
public static class AutomationTestRun
{
    // onRunning is told true once the test starts and false when it has finished, before the result opens.
    public static async Task RunAsync(
        AutomationRule rule,
        string kioskName,
        bool engineEnabled,
        IAutomationRuleService rules,
        IDialogService dialogs,
        INotificationService notifications,
        Func<bool, Task> onRunning)
    {
        Result<List<AutomationActionDescription>> described = await rules.DescribeActionsAsync(rule.Id);

        if (!described.IsSuccess || described.Data is not List<AutomationActionDescription> descriptions)
        {
            notifications.ShowError(described.Error ?? "Couldn't read the rule's actions.");
            return;
        }

        DialogResult confirm = await dialogs.ShowDialogAsync<ConfirmAutomationTestRunDialog>(options =>
        {
            options.Width = "560px";
            options.Modal = true;
            options.Parameters.Add(nameof(ConfirmAutomationTestRunDialog.Rule), rule);
            options.Parameters.Add(nameof(ConfirmAutomationTestRunDialog.KioskName), kioskName);
            options.Parameters.Add(nameof(ConfirmAutomationTestRunDialog.EngineEnabled), engineEnabled);
            options.Parameters.Add(nameof(ConfirmAutomationTestRunDialog.Actions), descriptions);
        });

        if (confirm.Cancelled || confirm.Value is not bool checkConditions)
        {
            return;
        }

        Result<AutomationTestRunResult> result;
        await onRunning(true);

        try
        {
            result = await rules.TestRunRuleAsync(rule.Id, checkConditions);
        }
        finally
        {
            await onRunning(false);
        }

        if (!result.IsSuccess || result.Data is not AutomationTestRunResult run)
        {
            notifications.ShowError(result.Error ?? "The test couldn't run.");
            return;
        }

        await dialogs.ShowDialogAsync<AutomationTestRunResultDialog>(options =>
        {
            options.Width = "560px";
            options.Modal = true;
            options.Parameters.Add(nameof(AutomationTestRunResultDialog.RuleName), rule.Name);
            options.Parameters.Add(nameof(AutomationTestRunResultDialog.Result), run);
            options.Parameters.Add(nameof(AutomationTestRunResultDialog.Descriptions), descriptions);
        });
    }
}
