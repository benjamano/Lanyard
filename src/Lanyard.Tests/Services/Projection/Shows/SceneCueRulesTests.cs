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
        Assert.IsTrue(SceneCueRules.Fires(type, SceneStart.Reached, null, Scene()));
        Assert.IsTrue(SceneCueRules.Fires(type, SceneStart.Reached, Scene(), Scene()));
    }

    [TestMethod]
    public void Fires_OneSceneShowComingRound_OnlyWhenItIsDrawnAgain()
    {
        ShowScene stays = Scene();
        ShowScene playsAgain = Scene(SceneAdvanceKind.VideoEnds);

        Assert.IsFalse(SceneCueRules.Fires(Clip, SceneStart.Reached, stays, stays));
        Assert.IsTrue(SceneCueRules.Fires(Clip, SceneStart.Reached, playsAgain, playsAgain));
        Assert.IsTrue(SceneCueRules.Fires(Clip, SceneStart.Asked, stays, stays));
    }

    [TestMethod]
    public void Fires_PickedUp_OnlyLights()
    {
        Assert.IsTrue(SceneCueRules.Fires(Lights, SceneStart.PickedUp, null, Scene()));
        Assert.IsFalse(SceneCueRules.Fires(Clip, SceneStart.PickedUp, null, Scene()));
        Assert.IsFalse(SceneCueRules.Fires(Music, SceneStart.PickedUp, null, Scene()));
    }

    [TestMethod]
    [DataRow(AutomationActionTypes.StartProjectionProgram)]
    [DataRow(AutomationActionTypes.StopProjectionProgram)]
    [DataRow(AutomationActionTypes.ProjectionProgramControl)]
    public void Fires_ShowActions_Never(string type) =>
        Assert.IsFalse(SceneCueRules.Fires(type, SceneStart.Asked, null, Scene()));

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

        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsTrue(leads.TryLead(show, kiosk, first));
        Assert.IsFalse(leads.TryLead(show, kiosk, second));
        Assert.IsTrue(leads.TryLead(show, Guid.NewGuid(), second));
        Assert.IsTrue(leads.TryLead(Guid.NewGuid(), kiosk, second));

        leads.Release(first);

        Assert.IsTrue(leads.TryLead(show, kiosk, second));
        Assert.IsFalse(leads.TryLead(show, kiosk, first));
    }
}
