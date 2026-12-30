using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

[TestClass]
public class SceneCueRulesTests
{
    private const string Lights = AutomationActionTypes.DmxSceneControl;
    private const string Clip = AutomationActionTypes.PlayAudioClip;
    private const string Music = AutomationActionTypes.MusicControl;

    private static ShowScene Scene(SceneAdvanceKind advance = SceneAdvanceKind.AfterTime) => new() { Id = Guid.NewGuid(), AdvanceKind = advance };

    [TestMethod]
    [DataRow(Lights)]
    [DataRow(Clip)]
    [DataRow(Music)]
    public void Fires_ReachedFromAnotherSceneOrTheStart_Yes(string type)
    {
        Assert.IsTrue(SceneCueRules.Fires(type, false, SceneStart.Reached, null, Scene()));
        Assert.IsTrue(SceneCueRules.Fires(type, false, SceneStart.Reached, Scene(), Scene()));
    }

    [TestMethod]
    public void Fires_OneSceneShowComingRound_OnlyWhenItIsDrawnAgain()
    {
        ShowScene stays = Scene();
        ShowScene playsAgain = Scene(SceneAdvanceKind.VideoEnds);

        Assert.IsFalse(SceneCueRules.Fires(Clip, false, SceneStart.Reached, stays, stays));
        Assert.IsTrue(SceneCueRules.Fires(Clip, false, SceneStart.Reached, playsAgain, playsAgain));
        Assert.IsTrue(SceneCueRules.Fires(Clip, false, SceneStart.Asked, stays, stays));
    }

    [TestMethod]
    public void Fires_PickedUp_OnlyLights()
    {
        Assert.IsTrue(SceneCueRules.Fires(Lights, false, SceneStart.PickedUp, null, Scene()));
        Assert.IsFalse(SceneCueRules.Fires(Lights, true, SceneStart.PickedUp, null, Scene()));
        Assert.IsFalse(SceneCueRules.Fires(Clip, false, SceneStart.PickedUp, null, Scene()));
        Assert.IsFalse(SceneCueRules.Fires(Music, false, SceneStart.PickedUp, null, Scene()));
    }

    [TestMethod]
    [DataRow(AutomationActionTypes.StartProjectionProgram)]
    [DataRow(AutomationActionTypes.StopProjectionProgram)]
    [DataRow(AutomationActionTypes.ProjectionProgramControl)]
    public void Fires_ShowActions_Never(string type) =>
        Assert.IsFalse(SceneCueRules.Fires(type, false, SceneStart.Asked, null, Scene()));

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
        leads.Start(first, Guid.NewGuid(), 0);
        leads.Start(second, Guid.NewGuid(), 0);

        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsFalse(leads.TryLead(show, kiosk, second));
        Assert.IsTrue(leads.TryLead(show, Guid.NewGuid(), second));
        Assert.IsTrue(leads.TryLead(Guid.NewGuid(), kiosk, second));

        leads.End(first);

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

        leads.Start(before, kiosk, 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, before));

        leads.Start(after, kiosk, 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, after));

        // The old loop finishing late mustn't take anything from the new run.
        leads.End(before);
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
        leads.Start(paused, Guid.NewGuid(), 0);
        leads.Start(playing, Guid.NewGuid(), 0);
        Assert.IsTrue(leads.TryLead(show, kiosk, paused));

        leads.Yield(paused);

        Assert.IsTrue(leads.TryLead(show, kiosk, playing));
        Assert.IsFalse(leads.TryLead(show, kiosk, paused));

        leads.Yield(playing);
        Assert.IsTrue(leads.TryLead(show, kiosk, paused));
    }
}
