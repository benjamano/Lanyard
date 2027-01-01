using Lanyard.Application.Services.Projection;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

[TestClass]
public class ShowTokensTests
{
    [TestMethod]
    public void Render_SwapsTokensForValuesAndFallbacks()
    {
        Dictionary<string, string?> values = new() { ["party.child-name"] = "Ava", ["game.last-winner"] = null };

        string text = ShowTokens.Render("Happy birthday {party.child-name}! Winner: {game.last-winner|nobody yet}",
            key => values.GetValueOrDefault(key));

        Assert.AreEqual("Happy birthday Ava! Winner: nobody yet", text);
    }

    [TestMethod]
    public void Render_UsesTheDefaultFallbackWhenATokenHasNone()
    {
        Assert.AreEqual("Hi friend", ShowTokens.Render("Hi {party.child-name}", _ => " ", _ => "friend"));
    }

    [TestMethod]
    public void OrdinaryBracesAreLeftAlone()
    {
        Assert.AreEqual("{Hello} {x}", ShowTokens.RenderFallbacks("{Hello} {x}"));
        Assert.AreEqual(0, ShowTokens.Find("{Hello} {x} {A.b}").Count);
    }

    [TestMethod]
    public void Token_DropsBracesFromTheFallback()
    {
        string token = ShowTokens.Token("game.top-score-today", "Be {first}");

        Assert.AreEqual("{game.top-score-today|Be first}", token);
        Assert.AreEqual(new ShowToken("game.top-score-today", "Be first"), ShowTokens.Find(token).Single());
    }
}

[TestClass]
public class ShowValidatorTests
{
    private static ShowScene TextScene(string text = "Hi") => new()
    {
        Id = Guid.NewGuid(),
        Layout = SceneLayout.Full,
        DurationMilliseconds = 5000,
        Layers = [new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 0, Kind = SceneLayerKind.Text, SettingsJson = SceneLayerSettingsJson.Serialize(new TextLayerSettings { Text = text }) }],
    };

    [TestMethod]
    public void ATextScene_IsValid()
    {
        Assert.IsTrue(ShowValidator.Validate([TextScene()]).IsSuccess);
    }

    [TestMethod]
    public void Cues_AreCheckedWithTheirScene()
    {
        SceneCue lights = new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Lights, KioskId = Guid.NewGuid(), ItemId = Guid.NewGuid() };
        SceneCue pause = new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Music, PausesMusic = true };

        Assert.IsNull(Error(lights, pause));
        StringAssert.Contains(Error(lights with { KioskId = null }), "choose the kiosk for its lights cue");
        StringAssert.Contains(Error(lights with { ItemId = null }), "choose the DMX scene for its lights cue");
        StringAssert.Contains(Error(lights with { LightsRun = SceneCueLightsRun.ForSeconds, Seconds = 0 }), "1 to 600 seconds");
        StringAssert.Contains(Error(new SceneCue { Id = Guid.NewGuid(), Kind = SceneCueKind.Clip }), "choose the audio clip");
        StringAssert.Contains(Error(pause with { PausesMusic = false }), "choose the playlist");
        StringAssert.Contains(Error(lights, lights), "the same one");
        StringAssert.Contains(Error([.. Enumerable.Range(0, 11).Select(_ => pause with { Id = Guid.NewGuid() })]), "at most 10");

        ShowScene unreadable = TextScene();
        unreadable.CuesJson = "{nonsense";
        StringAssert.Contains(ShowValidator.Validate([unreadable]).Error, "couldn't be read");

        static string? Error(params SceneCue[] cues)
        {
            ShowScene scene = TextScene();
            scene.CuesJson = SceneCues.Serialize(cues);
            return ShowValidator.Validate([scene]).Error;
        }
    }

    [TestMethod]
    public void ASlotTheLayoutDoesntHave_IsRefused()
    {
        ShowScene scene = TextScene();
        scene.Layers[0].Slot = 1;

        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess);

        scene.Layout = SceneLayout.SplitLeftRight;
        Assert.IsTrue(ShowValidator.Validate([scene]).IsSuccess);
    }

    [TestMethod]
    public void TwoLayersInOneSlot_AreRefused()
    {
        ShowScene scene = TextScene();
        scene.Layers.Add(new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 0, Kind = SceneLayerKind.Text, SettingsJson = "{}" });

        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess);
    }

    [TestMethod]
    public void VideoEndsWithoutAVideo_IsRefused_AndWithASlotVideoIsFine()
    {
        ShowScene scene = TextScene();
        scene.AdvanceKind = SceneAdvanceKind.VideoEnds;
        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess);

        Guid file = Guid.NewGuid();
        scene.Layout = SceneLayout.SplitLeftRight;
        scene.Layers.Add(new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 1, Kind = SceneLayerKind.Video, SettingsJson = SceneLayerSettingsJson.Serialize(new VideoLayerSettings { FileId = file }) });

        Assert.IsTrue(ShowValidator.Validate([scene]).IsSuccess);
        Assert.AreEqual(file, ShowValidator.FindAdvanceVideo(scene));
    }

    [TestMethod]
    public void GameEvent_NeedsValidWaitSettings()
    {
        ShowScene scene = TextScene();
        scene.AdvanceKind = SceneAdvanceKind.GameEvent;
        scene.AdvanceSettingsJson = "{}";
        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess);

        scene.AdvanceSettingsJson = new GameWaitSettings(ProjectionGameEvent.TimeLeftBelow, Guid.NewGuid(), 30, null).ToJson();
        Assert.IsTrue(ShowValidator.Validate([scene]).IsSuccess);

        scene.AdvanceSettingsJson = new GameWaitSettings(ProjectionGameEvent.TimeLeftBelow, Guid.NewGuid(), null, null).ToJson();
        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess, "Time left below needs its seconds");
    }

    [TestMethod]
    [DataRow("#12ab9F", true)]
    [DataRow("red", false)]
    [DataRow("#123", false)]
    public void BackgroundColour_MustBeAHexColour(string colour, bool valid)
    {
        ShowScene scene = TextScene();
        scene.BackgroundKind = SceneBackgroundKind.Colour;
        scene.BackgroundColour = colour;

        Assert.AreEqual(valid, ShowValidator.Validate([scene]).IsSuccess);
    }

    [TestMethod]
    public void ImageBackgroundWithoutAFile_IsRefused()
    {
        ShowScene scene = TextScene();
        scene.BackgroundKind = SceneBackgroundKind.Image;

        Assert.IsFalse(ShowValidator.Validate([scene]).IsSuccess);
    }

    [TestMethod]
    public void TooLongText_IsRefused()
    {
        Assert.IsFalse(ShowValidator.Validate([TextScene(new string('a', ShowValidator.MaxTextLength + 1))]).IsSuccess);
    }

    [TestMethod]
    public void InactiveScenesArentChecked()
    {
        ShowScene broken = TextScene();
        broken.DurationMilliseconds = 0;
        broken.IsActive = false;

        Assert.IsTrue(ShowValidator.Validate([TextScene(), broken]).IsSuccess);
    }

    [TestMethod]
    public void ReferencedIds_CollectsFilesDashboardsAndKiosks()
    {
        Guid bg = Guid.NewGuid(), dash = Guid.NewGuid(), kiosk = Guid.NewGuid();

        ShowScene scene = new()
        {
            Id = Guid.NewGuid(),
            Layout = SceneLayout.Full,
            BackgroundKind = SceneBackgroundKind.Image,
            BackgroundFileId = bg,
            DurationMilliseconds = 5000,
            AdvanceKind = SceneAdvanceKind.GameEvent,
            AdvanceSettingsJson = new GameWaitSettings(ProjectionGameEvent.GameEnds, kiosk, null, null).ToJson(),
            Layers = [new ShowSceneLayer { Id = Guid.NewGuid(), Slot = 0, Kind = SceneLayerKind.Dashboard, SettingsJson = SceneLayerSettingsJson.Serialize(new DashboardLayerSettings { DashboardId = dash }) }],
        };

        ShowValidator.ShowReferences refs = ShowValidator.ReferencedIds([scene]);

        CollectionAssert.AreEquivalent(new[] { bg }, refs.FileIds.ToArray());
        CollectionAssert.AreEquivalent(new[] { dash }, refs.DashboardIds.ToArray());
        CollectionAssert.AreEquivalent(new[] { kiosk }, refs.LaserKioskIds.ToArray());
    }

    [TestMethod]
    public void GameWaitJsonWithoutAnEvent_IsRefusedNotReadAsGetReady()
    {
        Assert.IsFalse(GameWaitSettings.ParseJson($"{{\"kioskClientId\":\"{Guid.NewGuid()}\"}}").IsSuccess);
    }

    [TestMethod]
    public void NullTextInLayerJson_IsAValidationAnswerNotACrash()
    {
        ShowScene scene = TextScene();
        scene.Layers[0].SettingsJson = "{\"text\":null}";

        Assert.IsTrue(ShowValidator.Validate([scene]).IsSuccess);
    }
}
