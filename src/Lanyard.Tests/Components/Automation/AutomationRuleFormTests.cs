#nullable enable

using System.Text.Json;
using Lanyard.App.Components.Automation;
using Lanyard.App.Components.Conditions;
using Lanyard.Application.Services;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Automation;

// The state behind the rule page and the classic rule window: what's loaded must be what's saved, and
// "unsaved changes" must mean exactly that.
[TestClass]
public class AutomationRuleFormTests
{
    private static readonly Guid Kiosk = Guid.NewGuid();
    private static readonly Guid Thing = Guid.NewGuid();

    private static AutomationRule Rule(AutomationTriggerType type) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Game starts",
        TriggerClientId = Kiosk,
        TriggerType = type,
        TriggerEvent = GameStatus.NotStarted,
        IsActive = true,
        IsEnabled = false
    };

    private static AutomationRuleForm Load(AutomationRule rule)
    {
        AutomationRuleForm form = AutomationRuleForm.FromDetails(rule);
        form.Actions = [.. rule.Actions.Select(AutomationActionRow.From)];
        return form;
    }

    [TestMethod]
    public void EveryTriggerType_KeepsItsOwnFieldsAndNoOthers()
    {
        foreach (AutomationTriggerType type in Enum.GetValues<AutomationTriggerType>())
        {
            AutomationRule rule = Rule(type);

            switch (type)
            {
                case AutomationTriggerType.ClientIdle:
                    rule.IdleThresholdMinutes = 12;
                    break;
                case AutomationTriggerType.Scheduled:
                    rule.ScheduledTimeOfDay = new TimeOnly(7, 45);
                    rule.ScheduledDaysOfWeek = "1,5";
                    break;
                case AutomationTriggerType.TimeRemainingBelow:
                    rule.TriggerThreshold = 90;
                    break;
                case AutomationTriggerType.ScoreThreshold:
                    rule.TriggerThreshold = 2500;
                    rule.TriggerScoreScope = AutomationScoreScope.Team;
                    rule.TriggerTeam = Team.Green;
                    break;
                case AutomationTriggerType.GameEnded:
                    rule.TriggerTeam = Team.Red;
                    break;
                case AutomationTriggerType.PartyMilestone:
                    rule.PartyLocationId = 3;
                    rule.PartyMilestone = PartyMilestone.EatTime;
                    rule.PartyLeadMinutes = 10;
                    rule.PartyRoom = "Jungle";
                    break;
            }

            AutomationRule saved = Load(rule).ToRule(rule.Id);

            Assert.AreEqual(rule.TriggerType, saved.TriggerType);
            Assert.AreEqual(rule.TriggerClientId, saved.TriggerClientId, $"{type}");
            Assert.AreEqual(rule.TriggerEvent, saved.TriggerEvent, $"{type}");
            Assert.AreEqual(rule.IdleThresholdMinutes, saved.IdleThresholdMinutes, $"{type}");
            Assert.AreEqual(rule.ScheduledTimeOfDay, saved.ScheduledTimeOfDay, $"{type}");
            Assert.AreEqual(rule.ScheduledDaysOfWeek, saved.ScheduledDaysOfWeek, $"{type}");
            Assert.AreEqual(rule.TriggerThreshold, saved.TriggerThreshold, $"{type}");
            Assert.AreEqual(rule.TriggerScoreScope, saved.TriggerScoreScope, $"{type}");
            Assert.AreEqual(rule.TriggerTeam, saved.TriggerTeam, $"{type}");
            Assert.AreEqual(rule.PartyLocationId, saved.PartyLocationId, $"{type}");
            Assert.AreEqual(rule.PartyMilestone, saved.PartyMilestone, $"{type}");
            Assert.AreEqual(rule.PartyLeadMinutes, saved.PartyLeadMinutes, $"{type}");
            Assert.AreEqual(rule.PartyRoom, saved.PartyRoom, $"{type}");
            Assert.IsFalse(saved.IsEnabled, $"{type}: a rule that's off must not come back on");
        }
    }

    [TestMethod]
    [DataRow(AutomationActionTypes.MusicControl, """{"TargetClientId":"K","Operation":"Play","PlaylistId":"T","ResumeIfLoaded":true,"Shuffle":"On","Repeat":"All"}""")]
    [DataRow(AutomationActionTypes.MusicControl, """{"TargetClientId":"K","Operation":"Pause","PlaylistId":null,"ResumeIfLoaded":false,"Shuffle":null,"Repeat":null}""")]
    [DataRow(AutomationActionTypes.StartProjectionProgram, """{"TargetClientId":"K","ProjectionProgramId":"T","DisplayIndex":1,"Repeat":1,"Priority":1}""")]
    [DataRow(AutomationActionTypes.StopProjectionProgram, """{"TargetClientId":"K","DisplayIndex":2}""")]
    [DataRow(AutomationActionTypes.ProjectionProgramControl, """{"TargetClientId":"K","Operation":"Start","ProjectionProgramId":"T","DisplayIndex":null}""")]
    [DataRow(AutomationActionTypes.DmxSceneControl, """{"TargetClientId":"K","Operation":"StartScene","SceneId":"T","HoldMilliseconds":2500}""")]
    [DataRow(AutomationActionTypes.PlayAudioClip, """{"TargetClientId":"K","AudioClipId":"T"}""")]
    public void AnAction_SavesTheSettingsItWasLoadedWith(string type, string template)
    {
        string json = template.Replace("\"K\"", $"\"{Kiosk}\"").Replace("\"T\"", $"\"{Thing}\"");
        AutomationRuleAction stored = new() { Id = Guid.NewGuid(), ActionType = type, ParametersJson = json, IsActive = true };

        AutomationActionRow row = AutomationActionRow.From(stored);

        Assert.IsTrue(JsonElement.DeepEquals(JsonElement.Parse(json), JsonElement.Parse(row.ToParametersJson())), row.ToParametersJson());
        Assert.IsTrue(row.IsValid, row.FirstError);
        Assert.AreEqual(stored.Id, row.ExistingActionId);
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("[]")]
    [DataRow("""{"TargetClientId":"0988a208-b670-4ccc-879b-d7e5e733928c","Operation":5}""")]
    public void AnUnreadableAction_OpensUnfinishedInsteadOfThrowing(string json)
    {
        AutomationRuleAction stored = new() { Id = Guid.NewGuid(), ActionType = AutomationActionTypes.MusicControl, ParametersJson = json, IsActive = true };

        AutomationActionRow row = AutomationActionRow.From(stored);

        Assert.AreEqual(stored.Id, row.ExistingActionId);
        Assert.IsFalse(row.IsValid);
    }

    [TestMethod]
    public void Snapshot_ChangesOnlyWhenSomethingThatWouldBeSavedDoes()
    {
        AutomationRule rule = Rule(AutomationTriggerType.GameStatusTransition);
        rule.Conditions = ConditionRows.ToConditions([new ConditionRow()]);
        rule.Actions = [new() { Id = Guid.NewGuid(), ActionType = AutomationActionTypes.MusicControl, ParametersJson = $$"""{"TargetClientId":"{{Kiosk}}","Operation":"Pause"}""", IsActive = true }];
        string clean = Load(rule).Snapshot();

        Assert.AreEqual(clean, Load(rule).Snapshot(), "loading twice isn't a change");

        // A field that belongs to another trigger type isn't saved, so it isn't a change either.
        AutomationRuleForm other = Load(rule);
        other.IdleThresholdMinutes = 99;
        Assert.AreEqual(clean, other.Snapshot());

        (string What, Action<AutomationRuleForm> Change)[] changes =
        [
            ("name", f => f.Name = "Renamed"),
            ("switched on", f => f.IsEnabled = true),
            ("trigger event", f => f.TriggerEventString = GameStatus.InGame.ToString()),
            ("condition time", f => f.Conditions[0].End = new TimeOnly(23, 0)),
            ("condition removed", f => f.Conditions.Clear()),
            ("condition added", f => f.Conditions.Add(new ConditionRow())),
            ("action setting", f => f.Actions[0].Operation = "Play"),
            ("action added", f => f.Actions.Add(new AutomationActionRow()))
        ];

        foreach ((string what, Action<AutomationRuleForm> change) in changes)
        {
            AutomationRuleForm form = Load(rule);
            change(form);
            Assert.AreNotEqual(clean, form.Snapshot(), what);
        }
    }

    [TestMethod]
    public void MovingAnAction_IsAChangeAndSetsTheRunningOrder()
    {
        AutomationRuleForm form = new() { Name = "Rule", TriggerClientIdString = Kiosk.ToString() };
        form.Actions.Add(new() { TargetClientIdString = Kiosk.ToString(), Operation = "Pause" });
        form.Actions.Add(new() { TargetClientIdString = Kiosk.ToString(), Operation = "Play" });
        string before = form.Snapshot();

        form.Actions.Reverse();

        Assert.AreNotEqual(before, form.Snapshot());
        List<AutomationRuleAction> saved = form.ToRule(Guid.NewGuid()).Actions;
        CollectionAssert.AreEqual(new[] { 0, 1 }, saved.Select(x => x.SortOrder).ToArray());
        StringAssert.Contains(saved[0].ParametersJson, "Play");
    }

    [TestMethod]
    public void AnUnfinishedForm_IsntValidAndCanStillBeDescribed()
    {
        AutomationRuleForm form = new();
        Assert.IsFalse(form.AreDetailsValid, "no name or kiosk");
        Assert.IsFalse(form.AreActionsValid, "no actions");

        form.Name = "Rule";
        form.TriggerClientIdString = Kiosk.ToString();
        Assert.IsTrue(form.AreDetailsValid);

        form.TriggerTypeString = AutomationTriggerType.ClientIdle.ToString();
        form.IdleThresholdMinutes = null;
        Assert.IsFalse(form.AreDetailsValid, "idle needs minutes");
        form.IdleThresholdMinutes = 5;

        AutomationRuleOptions options = new();

        foreach (string type in new[] { AutomationActionTypes.StartProjectionProgram, AutomationActionTypes.ProjectionProgramControl, AutomationActionTypes.DmxSceneControl, AutomationActionTypes.PlayAudioClip })
        {
            AutomationActionRow row = new() { ActionType = type, TargetClientIdString = Kiosk.ToString() };
            form.Actions = [row];

            Assert.IsNotNull(row.FirstError, $"{type} needs something chosen");
            Assert.IsFalse(form.IsValid, type);
            Assert.IsNotEmpty(AutomationRuleText.Action(row, options), type);
            Assert.IsNotEmpty(form.Snapshot());
        }

        form.Actions = [new() { TargetClientIdString = Kiosk.ToString() }];
        Assert.IsTrue(form.IsValid);

        form.Conditions.Add(new() { ConditionType = AutomationConditionType.DaysOfWeek });
        Assert.IsFalse(form.IsValid, "a day condition with no days");
    }

    [TestMethod]
    public void EveryConditionType_HasALineOfItsOwn()
    {
        AutomationRuleOptions options = new()
        {
            Clients = [new ClientConnectedDTO { Id = Kiosk, Name = "Arena PC" }],
            Locations = [new Location { Id = 3, CompanyId = 1, Name = "Ipswich" }]
        };

        Dictionary<AutomationConditionType, string> expected = new()
        {
            [AutomationConditionType.TimeWindow] = "Time is between 18:00 and 22:00",
            [AutomationConditionType.DaysOfWeek] = "Day is Mon, Sun",
            [AutomationConditionType.ClientGameStatus] = "Arena PC isn't in a game",
            [AutomationConditionType.PartyInProgress] = "A party is on at Ipswich, Jungle",
            [AutomationConditionType.DuringOpeningHours] = "Ipswich is open"
        };

        foreach (AutomationConditionType type in Enum.GetValues<AutomationConditionType>())
        {
            ConditionRow row = new() { ConditionType = type, Days = [DayOfWeek.Sunday, DayOfWeek.Monday], ClientIdString = Kiosk.ToString(), LocationIdString = "3", Room = " Jungle " };

            Assert.AreEqual(expected[type], AutomationRuleText.Condition(row, options));
            Assert.IsNotEmpty(AutomationRuleText.Condition(new ConditionRow { ConditionType = type }, options));
        }
    }

    [TestMethod]
    public void AnActionsSecondLine_NamesItsKioskAndScreen()
    {
        AutomationRuleOptions options = new() { Clients = [new ClientConnectedDTO { Id = Kiosk, Name = "Arena PC" }] };

        Assert.AreEqual("Arena PC, screen 2", AutomationRuleText.ActionDetail(
            new() { ActionType = AutomationActionTypes.StopProjectionProgram, TargetClientIdString = Kiosk.ToString(), DisplayIndexString = "1" }, options));
        Assert.AreEqual("Arena PC, shuffle on", AutomationRuleText.ActionDetail(
            new() { TargetClientIdString = Kiosk.ToString(), Shuffle = MusicControlActionExecutor.On }, options));
        Assert.AreEqual("No kiosk chosen", AutomationRuleText.ActionDetail(new(), options));
        Assert.AreEqual("A deleted kiosk", AutomationRuleText.ActionDetail(new() { TargetClientIdString = Thing.ToString() }, options));
    }
}
