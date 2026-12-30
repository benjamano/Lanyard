using System.Reflection;
using Lanyard.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// An action type with no registered executor saves fine and then silently does nothing: the engine
// only records "Action type not supported" (see the automation-engine skill). This boots the real
// container and checks every AutomationActionTypes constant has an executor, and the rule dialog
// offers it, so a new type can't half-ship.
[TestClass]
public class AutomationActionDispatchCoverageTests
{
    private static IEnumerable<string> ActionTypes => typeof(AutomationActionTypes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(x => x.IsLiteral && x.FieldType == typeof(string))
        .Select(x => (string)x.GetRawConstantValue()!);

    [TestMethod]
    public void EveryActionType_HasARegisteredExecutor()
    {
        using CustomWebApplicationFactory factory = new();
        factory.CreateClient();

        List<IActionExecutor> executors = factory.Services.GetServices<IActionExecutor>().ToList();

        List<string> missing = ActionTypes.Where(type => !executors.Any(e => e.CanHandle(type))).ToList();

        Assert.AreEqual(0, missing.Count, $"No IActionExecutor handles: {string.Join(", ", missing)}");
    }

    // The engine and the rule save check every action's kiosk (and playlist, program, scene or
    // clip) against the rule's company through AutomationActionTargets. A type it doesn't know
    // reads as "no targets" and would skip that check, so each one must be listed there.
    [TestMethod]
    public void EveryActionType_HasItsTargetsCheckedForTheRulesCompany()
    {
        List<string> missing = ActionTypes.Where(type => !AutomationActionTargets.IsKnown(type)).ToList();

        Assert.AreEqual(0, missing.Count, $"AutomationActionTargets doesn't know: {string.Join(", ", missing)}");
    }

    // The test-run confirm and result dialogs describe each action in plain words. A type with no
    // arm in AutomationActionDescriptions falls back to its raw constant ("PlayAudioClip"), which
    // nothing flags.
    [TestMethod]
    public void EveryActionType_IsDescribedInPlainWords()
    {
        List<string> problems = [];

        foreach (string type in ActionTypes)
        {
            string text = AutomationActionDescriptions.Describe(type, "{}", _ => "Arena", (_, _) => "Thing");

            if (text.StartsWith(type, StringComparison.Ordinal) || text == "An action whose settings couldn't be read")
            {
                problems.Add($"{type}: described as \"{text}\"");
            }
        }

        Assert.AreEqual(0, problems.Count, "Add these to AutomationActionDescriptions.Describe:\n" + string.Join('\n', problems));
    }

    [TestMethod]
    public void EveryActionType_IsOfferedInTheRuleEditors()
    {
        // The rule page and the classic rule window both use these fields.
        string dialog = File.ReadAllText(FindRepoFile("src/Lanyard.Server/LanyardApp/Components/Automation/AutomationActionFields.razor"));

        List<string> fields = typeof(AutomationActionTypes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(x => x.IsLiteral)
            .Select(x => x.Name)
            .Where(name => !dialog.Contains($"<FluentOption Value=\"@AutomationActionTypes.{name}\">"))
            .ToList();

        Assert.AreEqual(0, fields.Count, $"Not offered in AutomationActionFields: {string.Join(", ", fields)}");
    }

    private static string FindRepoFile(string relativePath)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);

        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relativePath)))
        {
            dir = dir.Parent;
        }

        Assert.IsNotNull(dir, $"Couldn't find {relativePath} above {AppContext.BaseDirectory}");
        return Path.Combine(dir.FullName, relativePath);
    }
}
