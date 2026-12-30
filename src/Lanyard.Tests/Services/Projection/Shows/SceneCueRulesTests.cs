using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

[TestClass]
public class SceneCueRulesTests
{
    private static ShowScene Scene(params SceneCue[] cues) => new() { Id = Guid.NewGuid(), CuesJson = SceneCues.Serialize(cues) };

    private static SceneCue Lights(Guid kiosk, SceneCueLightsRun run = SceneCueLightsRun.UntilNextCue) =>
        new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Lights, KioskId = kiosk, ItemId = Guid.NewGuid(), LightsRun = run };

    [TestMethod]
    public void Starts_OneSceneShowComingRound_OnlyWhenItIsDrawnAgain()
    {
        ShowScene stays = Scene();
        ShowScene playsAgain = Scene();
        playsAgain.AdvanceKind = SceneAdvanceKind.VideoEnds;

        Assert.IsTrue(SceneCueRules.Starts(SceneStart.Reached, null, stays));
        Assert.IsTrue(SceneCueRules.Starts(SceneStart.Reached, Scene(), stays));
        Assert.IsFalse(SceneCueRules.Starts(SceneStart.Reached, stays, stays));
        Assert.IsTrue(SceneCueRules.Starts(SceneStart.Reached, playsAgain, playsAgain));
        Assert.IsTrue(SceneCueRules.Starts(SceneStart.Asked, stays, stays));
    }

    [TestMethod]
    [DataRow(SceneCueKind.Lights, SceneCueLightsRun.UntilNextCue, true)]
    [DataRow(SceneCueKind.Lights, SceneCueLightsRun.UntilSceneEnds, true)]
    [DataRow(SceneCueKind.Lights, SceneCueLightsRun.ForSeconds, false)]
    [DataRow(SceneCueKind.Clip, SceneCueLightsRun.UntilNextCue, false)]
    [DataRow(SceneCueKind.Music, SceneCueLightsRun.UntilNextCue, false)]
    public void Fires_PickedUp_OnlyLightsThatStayOn(SceneCueKind kind, SceneCueLightsRun run, bool whenPickedUp)
    {
        SceneCue cue = new() { Kind = kind, LightsRun = run };

        Assert.AreEqual(whenPickedUp, SceneCueRules.Fires(cue, SceneStart.PickedUp));
        Assert.IsTrue(SceneCueRules.Fires(cue, SceneStart.Reached));
        Assert.IsTrue(SceneCueRules.Fires(cue, SceneStart.Asked));
    }

    [TestMethod]
    public void LightsStillOn_TakesTheLastSetForEachKiosk()
    {
        Guid arena = Guid.NewGuid();
        Guid lobby = Guid.NewGuid();
        SceneCue old = Lights(arena);
        SceneCue latest = Lights(arena);
        SceneCue inLobby = Lights(lobby);
        SceneCue brief = Lights(arena, SceneCueLightsRun.UntilSceneEnds);
        SceneCue later = Lights(Guid.NewGuid());
        List<ShowScene> scenes = [Scene(old, inLobby), Scene(latest), Scene(brief), Scene(), Scene(later)];

        CollectionAssert.AreEquivalent(new[] { latest, inLobby }, SceneCueRules.LightsStillOn(scenes, 3, [2, 1, 0]));
        CollectionAssert.AreEquivalent(new[] { latest, inLobby, later }, SceneCueRules.LightsStillOn(scenes, 3, [2, 1, 0, 4]));
        CollectionAssert.AreEquivalent(new[] { inLobby }, SceneCueRules.LightsStillOn(scenes, 1, [0]), "the scene sets the arena itself");
        Assert.AreEqual(0, SceneCueRules.LightsStillOn(scenes, 0, []).Count);
        CollectionAssert.AreEquivalent(new[] { old, inLobby }, SceneCueRules.LightsStillOn(scenes, 3, [2, 0]), "a scene that was skipped set nothing");
    }

    [TestMethod]
    public void CanReach_AnotherLocation_No()
    {
        Guid screen = Guid.NewGuid();
        Guid lights = Guid.NewGuid();

        Assert.IsTrue(SceneCueRules.CanReach(screen, 1, lights, 1));
        Assert.IsFalse(SceneCueRules.CanReach(screen, 1, lights, 2));
        Assert.IsTrue(SceneCueRules.CanReach(screen, null, lights, 2));
        Assert.IsTrue(SceneCueRules.CanReach(screen, 1, screen, 1));
    }

    [TestMethod]
    public void Leads_SameShowOnTwoScreens_FirstLeadsUntilItEnds()
    {
        SceneCueLeads leads = new();
        Guid show = Guid.NewGuid();
        Guid kiosk = Guid.NewGuid();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        leads.Start(first, 1, Guid.NewGuid(), 0);
        leads.Start(second, 2, Guid.NewGuid(), 0);

        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsFalse(leads.TryLead(show, kiosk, second));
        Assert.IsTrue(leads.TryLead(show, Guid.NewGuid(), second));
        Assert.IsTrue(leads.TryLead(Guid.NewGuid(), kiosk, second));

        CollectionAssert.AreEqual(new[] { (show, kiosk) }, leads.End(first).ToArray());

        Assert.IsTrue(leads.TryLead(show, kiosk, second));
        Assert.IsFalse(leads.TryLead(show, kiosk, first));
    }

    [TestMethod]
    public void Leads_ShowRestartedOnItsScreen_NewRunLeadsAtOnce()
    {
        SceneCueLeads leads = new();
        Guid show = Guid.NewGuid();
        Guid kiosk = Guid.NewGuid();
        Guid before = Guid.NewGuid();
        Guid after = Guid.NewGuid();

        leads.Start(before, 3, kiosk, 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, before));

        leads.Start(after, 4, kiosk, 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, after));

        // The old loop finishing late mustn't take anything from the new run.
        leads.End(before);
        Assert.IsFalse(leads.TryLead(show, kiosk, before));
        Assert.IsTrue(leads.TryLead(show, kiosk, after));
    }

    [TestMethod]
    public void Leads_LateWordOfAReplacedRun_DoesNotPushOutTheNewOne()
    {
        SceneCueLeads leads = new();
        Guid show = Guid.NewGuid();
        Guid kiosk = Guid.NewGuid();
        Guid before = Guid.NewGuid();
        Guid after = Guid.NewGuid();

        leads.Start(after, 2, kiosk, 0);
        leads.Start(before, 1, kiosk, 0);

        Assert.IsFalse(leads.TryLead(show, kiosk, before));
        Assert.IsTrue(leads.TryLead(show, kiosk, after));
    }

    [TestMethod]
    public void Leads_PausedScreen_LetsAnotherTakeOver()
    {
        SceneCueLeads leads = new();
        Guid show = Guid.NewGuid();
        Guid kiosk = Guid.NewGuid();
        Guid paused = Guid.NewGuid();
        Guid playing = Guid.NewGuid();
        leads.Start(paused, 5, Guid.NewGuid(), 0);
        leads.Start(playing, 6, Guid.NewGuid(), 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, paused));

        leads.Yield(paused);

        Assert.IsTrue(leads.TryLead(show, kiosk, playing));
        Assert.IsFalse(leads.TryLead(show, kiosk, paused));

        leads.Yield(playing);
        Assert.IsTrue(leads.TryLead(show, kiosk, paused));
    }
}
