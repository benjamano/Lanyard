using System.Text.RegularExpressions;
using Lanyard.App.Components.Conditions;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Condition and trigger types, like action types, are handled in several files that nothing ties
// together at compile time (see the automation-engine skill). A condition type the evaluator
// doesn't know fails closed, so every rule using it is skipped forever as "misconfigured". A
// trigger type the engine never looks at saves fine and never fires. These check every enum value
// against each place it has to be handled.
[TestClass]
public class AutomationConditionAndTriggerCoverageTests
{
    // The rule page and the classic rule window both use these fields.
    private const string TriggerFields = "src/Lanyard.Server/LanyardApp/Components/Automation/AutomationTriggerFields.razor";
    private const string ConditionEditor = "src/Lanyard.Server/LanyardApp/Components/Conditions/ConditionFields.razor";
    private const string Engine = "src/Lanyard.Server/LanyardServices/Services/Automation/AutomationEngineService.cs";

    // A row with every type's fields filled in, as the editor would hold it once someone picked a
    // kiosk, a location and some days.
    private static ConditionRow FilledRow(AutomationConditionType type) => new()
    {
        ConditionType = type,
        Start = new TimeOnly(9, 0),
        End = new TimeOnly(17, 0),
        Days = [DayOfWeek.Monday],
        ClientIdString = Guid.NewGuid().ToString(),
        // Bools the opposite of ConditionRow's defaults, so a field From() forgets shows up.
        InGame = true,
        LocationIdString = "1",
        Open = false,
        PartyInProgress = false,
        Room = "Room 1"
    };

    // The editor's rows become stored conditions through ConditionRows (which throws for a type it
    // doesn't know) and come back through ConditionRows.From. Validate says "Unknown condition
    // type" for a type it has no case for.
    [TestMethod]
    public void EveryConditionType_SavesFromTheEditorAndValidates()
    {
        List<string> problems = [];

        foreach (AutomationConditionType type in Enum.GetValues<AutomationConditionType>())
        {
            AutomationRuleCondition condition;

            try
            {
                condition = ConditionRows.ToConditions([FilledRow(type)]).Single();
            }
            catch (InvalidOperationException ex)
            {
                problems.Add($"{type}: {ex.Message}");
                continue;
            }

            string? error = AutomationConditionParameters.Validate(type, condition.ParametersJson);

            if (error is not null)
            {
                problems.Add($"{type}: a filled-in editor row doesn't validate: {error}");
                continue;
            }

            ConditionRow reloaded = ConditionRows.From(condition);
            string resaved = ConditionRows.ToConditions([reloaded]).Single().ParametersJson;

            if (reloaded.ConditionType != type || resaved != condition.ParametersJson)
            {
                problems.Add($"{type}: doesn't reload into the editor as it was saved (add a case to ConditionRows.From)");
            }
        }

        Assert.AreEqual(0, problems.Count, string.Join('\n', problems));
    }

    [TestMethod]
    public void EveryConditionType_IsKnownToTheEvaluator()
    {
        List<string> problems = [];

        foreach (AutomationConditionType type in Enum.GetValues<AutomationConditionType>())
        {
            // Not through ConditionRows, so this test fails only for the evaluator.
            AutomationRuleCondition condition = new() { Id = Guid.NewGuid(), ConditionType = type, ParametersJson = "{}", IsActive = true };

            AutomationConditionCheck check = AutomationConditionEvaluator.Evaluate(
                [condition], 1, DateTime.UtcNow, _ => null, _ => false, _ => null, _ => []);

            if (check.Reason?.StartsWith("Unknown condition type", StringComparison.Ordinal) == true)
            {
                problems.Add($"{type}: AutomationConditionEvaluator has no case for it");
            }
        }

        Assert.AreEqual(0, problems.Count, string.Join('\n', problems));
    }

    // Source scan: the editor is a Razor component and this project has no component renderer, so
    // reading the markup is the only way to check the dropdown offers each type.
    [TestMethod]
    public void EveryConditionType_IsOfferedInTheConditionEditor()
    {
        string editor = ReadSource(ConditionEditor);

        List<AutomationConditionType> missing = [.. Enum.GetValues<AutomationConditionType>()
            .Where(type => !editor.Contains($"<FluentOption Value=\"@AutomationConditionType.{type}.ToString()\">"))];

        Assert.AreEqual(0, missing.Count, "Not offered in ConditionFields: " + string.Join(", ", missing));
    }

    // Source scans, for the same reason, plus: the engine dispatches each trigger type from a
    // different hosted-service loop, so there's no single method to call per type. This only
    // proves the engine's code (comments left out) names the type; a type it never names can't be
    // firing, but one it names isn't guaranteed to be.
    [TestMethod]
    public void EveryTriggerType_IsOfferedInTheRuleEditorsAndNamedByTheEngine()
    {
        string dialog = ReadSource(TriggerFields);
        string engine = Regex.Replace(ReadSource(Engine), @"//.*$", "", RegexOptions.Multiline);
        List<string> problems = [];

        foreach (AutomationTriggerType type in Enum.GetValues<AutomationTriggerType>())
        {
            if (!dialog.Contains($"<FluentOption Value=\"@AutomationTriggerType.{type}.ToString()\">"))
            {
                problems.Add($"{type}: not offered in AutomationTriggerFields");
            }

            // Only a dashboard button runs these, whatever their type: see RunFromButtonAsync.
            if (type != AutomationTriggerType.ButtonPress && !Regex.IsMatch(engine, $@"AutomationTriggerType\.{type}\b"))
            {
                problems.Add($"{type}: AutomationEngineService never names it, so rules with it never fire");
            }
        }

        Assert.AreEqual(0, problems.Count, string.Join('\n', problems));
    }

    private static string ReadSource(string relativePath)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relativePath)))
        {
            directory = directory.Parent;
        }

        Assert.IsNotNull(directory, $"Couldn't find {relativePath} above {AppContext.BaseDirectory}");

        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }
}
