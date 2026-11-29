using Lanyard.Application.Services.Projection;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>Old projection steps become scenes that look and time the same.</summary>
[TestClass]
public class ShowStepConverterTests
{
    private static int _sort;

    private static ProjectionProgramStep Step(string template, int hold, params (string Name, string? Value, string? Binding)[] values)
    {
        ProjectionProgramStepTemplate tmpl = new() { Id = Guid.NewGuid(), Name = template, IsActive = true };

        return new ProjectionProgramStep
        {
            Id = Guid.NewGuid(),
            TemplateId = tmpl.Id,
            Template = tmpl,
            SortOrder = _sort++,
            HoldForMilliseconds = hold,
            IsActive = true,
            ParameterValues = values.Select(v => new ProjectionProgramParameterValue
            {
                Id = Guid.NewGuid(),
                Value = v.Value,
                BindingKey = v.Binding,
                Parameter = new ProjectionProgramStepTemplateParameter { Id = Guid.NewGuid(), TemplateId = tmpl.Id, Name = v.Name, DataType = "String", IsActive = true },
            }).ToList(),
        };
    }

    private static T Settings<T>(ShowScene scene) where T : new() =>
        SceneLayerSettingsJson.Deserialize<T>(scene.Layers.Single().SettingsJson);

    [TestMethod]
    public void ShowText_BecomesAFullScreenTextScene()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.ShowText, 8000, (ProjectionParameterNames.Text, "Welcome!", null))]);

        ShowScene scene = scenes.Single();
        Assert.AreEqual(SceneLayout.Full, scene.Layout);
        Assert.AreEqual(8000, scene.DurationMilliseconds);
        Assert.AreEqual(SceneAdvanceKind.AfterTime, scene.AdvanceKind);
        Assert.AreEqual(SceneTransition.Cut, scene.Transition);
        Assert.AreEqual(SceneLayerKind.Text, scene.Layers.Single().Kind);
        Assert.AreEqual("Welcome!", Settings<TextLayerSettings>(scene).Text);
    }

    [TestMethod]
    public void BoundText_BecomesATokenWithItsFallback()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "Our star", ProjectionBindingKeys.PartyChildName))]);

        string text = Settings<TextLayerSettings>(scenes.Single()).Text;
        Assert.AreEqual("{party.child-name|Our star}", text);
        Assert.AreEqual("Our star", ShowTokens.RenderFallbacks(text));
    }

    [TestMethod]
    public void BoundTextWithBlankFallback_UsesTheSourcesDefault()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "  ", ProjectionBindingKeys.LastGameWinner))]);

        string expected = ProjectionBindingCatalogue.FallbackFor(ProjectionBindingKeys.LastGameWinner, null)!;
        Assert.AreEqual(expected, ShowTokens.RenderFallbacks(Settings<TextLayerSettings>(scenes.Single()).Text));
    }

    [TestMethod]
    public void ZeroHold_GetsTheOldFiveSecondDefault()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.ShowText, 0, (ProjectionParameterNames.Text, "Hi", null))]);

        Assert.AreEqual(ProjectionSequence.DefaultHoldMilliseconds, scenes.Single().DurationMilliseconds);
    }

    [TestMethod]
    public void Video_BecomesAVideoBackgroundWithItsVolumeAndRepeat()
    {
        Guid file = Guid.NewGuid();

        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.PlayVideo, 30000,
            (ProjectionParameterNames.Video, file.ToString(), null),
            (ProjectionParameterNames.ShouldRepeat, "True", null),
            (ProjectionParameterNames.Volume, "40", null))]);

        ShowScene scene = scenes.Single();
        Assert.AreEqual(SceneBackgroundKind.Video, scene.BackgroundKind);
        Assert.AreEqual(file, scene.BackgroundFileId);
        Assert.AreEqual(40, scene.BackgroundVolume);
        Assert.IsTrue(scene.BackgroundLoop);
        Assert.AreEqual(SceneAdvanceKind.AfterTime, scene.AdvanceKind);
        Assert.AreEqual(30000, scene.DurationMilliseconds);
        Assert.AreEqual(0, scene.Layers.Count);
    }

    [TestMethod]
    public void VideoWaitingForItsEnd_AdvancesWhenTheVideoEndsAndDoesntLoop()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.PlayVideo, 10000,
            (ProjectionParameterNames.Video, Guid.NewGuid().ToString(), null),
            (ProjectionParameterNames.ShouldRepeat, "True", null),
            (ProjectionParameterNames.WaitUntilVideoEnds, "True", null))]);

        Assert.AreEqual(SceneAdvanceKind.VideoEnds, scenes.Single().AdvanceKind);
        Assert.IsFalse(scenes.Single().BackgroundLoop);
    }

    [TestMethod]
    [DataRow(null, 1)]
    [DataRow("", 1)]
    [DataRow("75", 75)]
    [DataRow("250", 100)]
    [DataRow("loud", 100)]
    public void VideoVolume_IsReadTheWayTheOldKioskPageReadIt(string? text, int expected)
    {
        Assert.AreEqual(expected, ShowStepConverter.VolumePercent(text));
    }

    [TestMethod]
    public void DashboardAndLiveCapture_BecomeTheirLayers()
    {
        Guid dashboard = Guid.NewGuid();

        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.Dashboard, 15000, (ProjectionParameterNames.Dashboard, dashboard.ToString(), null)),
            Step(ProjectionTemplateNames.LiveCapture, 20000, (ProjectionParameterNames.VideoDevice, "abc+Cam", null), (ProjectionParameterNames.EnableAudio, "true", null)),
        ]);

        Assert.AreEqual(dashboard, Settings<DashboardLayerSettings>(scenes[0]).DashboardId);
        CameraLayerSettings camera = Settings<CameraLayerSettings>(scenes[1]);
        Assert.AreEqual("abc+Cam", camera.VideoDevice);
        Assert.IsTrue(camera.EnableAudio);
    }

    [TestMethod]
    public void DelayAfterATimedScene_LengthensIt()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", null)),
            Step(ProjectionTemplateNames.Delay, 3000),
        ]);

        Assert.AreEqual(1, scenes.Count);
        Assert.AreEqual(8000, scenes[0].DurationMilliseconds);
    }

    [TestMethod]
    public void DelayFirst_IsABlankScene()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([Step(ProjectionTemplateNames.Delay, 3000)]);

        Assert.AreEqual(1, scenes.Count);
        Assert.AreEqual(0, scenes[0].Layers.Count);
        Assert.AreEqual(3000, scenes[0].DurationMilliseconds);
    }

    [TestMethod]
    public void WaitForGame_IsACopyOfThePreviousSceneThatWaitsForTheEvent()
    {
        Guid kiosk = Guid.NewGuid();

        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "Get ready", null)),
            Step(GameWaitStepNames.Template, 10000,
                (GameWaitStepNames.GameEventParameter, nameof(ProjectionGameEvent.GameStarts), null),
                (GameWaitStepNames.LaserKioskParameter, kiosk.ToString(), null),
                (GameWaitStepNames.GiveUpAfterParameter, "20", null)),
        ]);

        Assert.AreEqual(2, scenes.Count);
        Assert.AreEqual(5000, scenes[0].DurationMilliseconds, "the first scene still shows for its own time before the wait starts");
        Assert.AreEqual(SceneAdvanceKind.GameEvent, scenes[1].AdvanceKind);
        Assert.AreEqual(SceneTransition.Cut, scenes[1].Transition);
        Assert.AreEqual("Get ready", Settings<TextLayerSettings>(scenes[1]).Text);
        Assert.AreNotEqual(scenes[0].Layers[0].Id, scenes[1].Layers[0].Id);

        var wait = GameWaitSettings.ParseJson(scenes[1].AdvanceSettingsJson);
        Assert.IsTrue(wait.IsSuccess, wait.Error);
        Assert.AreEqual(ProjectionGameEvent.GameStarts, wait.Data!.Event);
        Assert.AreEqual(kiosk, wait.Data.KioskClientId);
        Assert.AreEqual(20, wait.Data.GiveUpAfterMinutes);
    }

    [TestMethod]
    public void DelayAfterAWait_IsAnotherCopyHeldForTheDelay()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "Game on", null)),
            Step(GameWaitStepNames.Template, 0,
                (GameWaitStepNames.GameEventParameter, nameof(ProjectionGameEvent.GameEnds), null),
                (GameWaitStepNames.LaserKioskParameter, Guid.NewGuid().ToString(), null)),
            Step(ProjectionTemplateNames.Delay, 4000),
        ]);

        Assert.AreEqual(3, scenes.Count);
        Assert.AreEqual(SceneAdvanceKind.AfterTime, scenes[2].AdvanceKind);
        Assert.AreEqual(4000, scenes[2].DurationMilliseconds);
        Assert.AreEqual("Game on", Settings<TextLayerSettings>(scenes[2]).Text);
    }

    [TestMethod]
    public void WaitThatDoesntParse_HoldsForItsTimeInstead()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", null)),
            Step(GameWaitStepNames.Template, 7000, (GameWaitStepNames.GameEventParameter, "Nonsense", null)),
        ]);

        Assert.AreEqual(SceneAdvanceKind.AfterTime, scenes[1].AdvanceKind);
        Assert.AreEqual(7000, scenes[1].DurationMilliseconds);
    }

    [TestMethod]
    public void InactiveStepsAreSkipped_AndScenesAreNumberedInStepOrder()
    {
        ProjectionProgramStep a = Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", null));
        ProjectionProgramStep gone = Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "Gone", null));
        ProjectionProgramStep b = Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "B", null));
        gone.IsActive = false;

        List<ShowScene> scenes = ShowStepConverter.Convert([b, gone, a]);

        CollectionAssert.AreEqual(new[] { "A", "B" }, scenes.Select(s => Settings<TextLayerSettings>(s).Text).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1 }, scenes.Select(s => s.SortOrder).ToArray());
    }

    [TestMethod]
    public void EveryConvertedSceneIsValid()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", ProjectionBindingKeys.TopScoreToday)),
            Step(ProjectionTemplateNames.PlayVideo, 9000, (ProjectionParameterNames.Video, Guid.NewGuid().ToString(), null)),
            Step(ProjectionTemplateNames.Delay, 1000),
            Step(ProjectionTemplateNames.Dashboard, 9000, (ProjectionParameterNames.Dashboard, Guid.NewGuid().ToString(), null)),
            Step(GameWaitStepNames.Template, 0,
                (GameWaitStepNames.GameEventParameter, nameof(ProjectionGameEvent.TimeLeftBelow), null),
                (GameWaitStepNames.LaserKioskParameter, Guid.NewGuid().ToString(), null),
                (GameWaitStepNames.SecondsLeftParameter, "60", null)),
        ]);

        var result = ShowValidator.Validate(scenes);
        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    [TestMethod]
    public void StepsWithNoTemplate_AreSkippedLikeTheOldRunnerDid()
    {
        ProjectionProgramStep orphan = Step(ProjectionTemplateNames.ShowText, 5000);
        orphan.Template = null;

        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", null)),
            orphan,
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "B", null)),
        ]);

        Assert.AreEqual(2, scenes.Count);
    }

    [TestMethod]
    public void HoldAfterAVideo_KeepsTheVideoPlayingRatherThanRestartingIt()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.PlayVideo, 10000,
                (ProjectionParameterNames.Video, Guid.NewGuid().ToString(), null),
                (ProjectionParameterNames.WaitUntilVideoEnds, "True", null)),
            Step(ProjectionTemplateNames.Delay, 4000),
        ]);

        Assert.AreEqual(2, scenes.Count, "a delay after a video-ends scene can't just lengthen it");
        Assert.IsTrue(scenes[1].ContinuePreviousBackground);
        Assert.AreEqual(scenes[0].BackgroundFileId, scenes[1].BackgroundFileId);
        Assert.IsFalse(scenes[0].ContinuePreviousBackground);
    }

    [TestMethod]
    public void HoldAfterText_DoesntMarkABackgroundToContinue()
    {
        List<ShowScene> scenes = ShowStepConverter.Convert([
            Step(ProjectionTemplateNames.ShowText, 5000, (ProjectionParameterNames.Text, "A", null)),
            Step(GameWaitStepNames.Template, 0,
                (GameWaitStepNames.GameEventParameter, nameof(ProjectionGameEvent.GameEnds), null),
                (GameWaitStepNames.LaserKioskParameter, Guid.NewGuid().ToString(), null)),
        ]);

        Assert.IsFalse(scenes[1].ContinuePreviousBackground);
    }
}
