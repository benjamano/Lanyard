using Lanyard.App.Components.Kiosk.Show;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection.Shows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Shows;

/// <summary>What the kiosk page tells showPlayer.js to play and fetch ahead.</summary>
[TestClass]
public class ShowPlayerPlanTests
{
    private static readonly Guid ShowId = Guid.NewGuid();

    private static ShowSceneLayer VideoLayer(int slot, Guid file, bool loop = true) => new()
    {
        Id = Guid.NewGuid(),
        Slot = slot,
        Kind = SceneLayerKind.Video,
        IsActive = true,
        SettingsJson = SceneLayerSettingsJson.Serialize(new VideoLayerSettings { FileId = file, Loop = loop, Volume = 50 }),
    };

    [TestMethod]
    public void BackgroundVideo_ReportsItsEnd_AndDoesntLoop_ForAVideoEndsScene()
    {
        Guid file = Guid.NewGuid();
        ShowScene scene = new() { BackgroundKind = SceneBackgroundKind.Video, BackgroundFileId = file, BackgroundLoop = true, BackgroundVolume = 30, AdvanceKind = SceneAdvanceKind.VideoEnds };

        ShowVideoMount mount = ShowPlayerPlan.Videos(ShowId, scene, 1, TimeSpan.Zero).Single();

        Assert.AreEqual(ShowPlayerPlan.BackgroundHostId(1), mount.HostId);
        Assert.AreEqual(ShowPlayerPlan.MediaUrl(ShowId, file), mount.Url);
        Assert.IsTrue(mount.ReportsEnd);
        Assert.IsFalse(mount.Loop);
        Assert.AreEqual(0.3, mount.Volume, 0.0001);
    }

    [TestMethod]
    public void OnlyTheFirstMatchingVideo_ReportsItsEnd()
    {
        Guid file = Guid.NewGuid();
        ShowScene scene = new()
        {
            Layout = SceneLayout.SplitLeftRight,
            AdvanceKind = SceneAdvanceKind.VideoEnds,
            Layers = [VideoLayer(0, file), VideoLayer(1, file)],
        };

        List<ShowVideoMount> mounts = ShowPlayerPlan.Videos(ShowId, scene, 0, TimeSpan.Zero);

        Assert.HasCount(2, mounts);
        Assert.AreEqual(1, mounts.Count(m => m.ReportsEnd));
        Assert.IsTrue(mounts.Single(m => !m.ReportsEnd).Loop);
    }

    [TestMethod]
    public void APageThatJoinsPartWay_SeeksItsVideos()
    {
        ShowScene scene = new() { BackgroundKind = SceneBackgroundKind.Video, BackgroundFileId = Guid.NewGuid() };

        Assert.AreEqual(12.5, ShowPlayerPlan.Videos(ShowId, scene, 0, TimeSpan.FromSeconds(12.5)).Single().SeekSeconds, 0.001);
    }

    [TestMethod]
    public void Preload_ListsTheNextScenesFilesOnce()
    {
        Guid image = Guid.NewGuid();
        Guid video = Guid.NewGuid();

        ShowScene scene = new()
        {
            Layout = SceneLayout.Grid2x2,
            BackgroundKind = SceneBackgroundKind.Image,
            BackgroundFileId = image,
            Layers =
            [
                VideoLayer(0, video),
                VideoLayer(1, video),
                new ShowSceneLayer { Slot = 2, Kind = SceneLayerKind.Image, IsActive = true, SettingsJson = SceneLayerSettingsJson.Serialize(new ImageLayerSettings { FileId = image }) },
            ],
        };

        List<ShowPreload> files = ShowPlayerPlan.Preload(ShowId, scene);

        CollectionAssert.AreEquivalent(
            new[] { (ShowPlayerPlan.MediaUrl(ShowId, image), "image"), (ShowPlayerPlan.MediaUrl(ShowId, video), "video") },
            files.Select(f => (f.Url, f.Kind)).ToArray());
    }

    [TestMethod]
    public void ACopyOfASlot_KeysTheSameAsTheOriginal()
    {
        ShowSceneLayer original = VideoLayer(1, Guid.NewGuid());
        ShowSceneLayer copy = new() { Id = Guid.NewGuid(), Slot = 1, Kind = original.Kind, SettingsJson = original.SettingsJson };

        Assert.AreEqual(ShowPlayerPlan.SlotKey(1, original), ShowPlayerPlan.SlotKey(1, copy));
        Assert.AreNotEqual(ShowPlayerPlan.SlotKey(1, original), ShowPlayerPlan.SlotKey(1, VideoLayer(1, Guid.NewGuid())));
    }

    [TestMethod]
    public void RepeatsScene_WhenTheSameSceneComesRoundAgain()
    {
        ShowScene scene = new() { Id = Guid.NewGuid(), AdvanceKind = SceneAdvanceKind.AfterTime };

        Assert.IsTrue(ShowPlayerPlan.RepeatsScene(ShowId, scene, ShowId, scene, redraw: false));
    }

    [TestMethod]
    public void DoesntRepeatScene_ForAnotherScene_AnotherShow_OrNothingOnScreen()
    {
        ShowScene scene = new() { Id = Guid.NewGuid() };
        ShowScene other = new() { Id = Guid.NewGuid() };

        Assert.IsFalse(ShowPlayerPlan.RepeatsScene(ShowId, other, ShowId, scene, redraw: false));
        Assert.IsFalse(ShowPlayerPlan.RepeatsScene(Guid.NewGuid(), scene, ShowId, scene, redraw: false));
        Assert.IsFalse(ShowPlayerPlan.RepeatsScene(ShowId, null, ShowId, scene, redraw: false));
    }

    [TestMethod]
    public void DoesntRepeatScene_ThatMovesOnWhenItsVideoEnds()
    {
        ShowScene scene = new() { Id = Guid.NewGuid(), AdvanceKind = SceneAdvanceKind.VideoEnds };

        Assert.IsFalse(ShowPlayerPlan.RepeatsScene(ShowId, scene, ShowId, scene, redraw: false));
    }

    [TestMethod]
    public void DoesntRepeatScene_WhenSomeoneSkippedToIt()
    {
        ShowScene scene = new() { Id = Guid.NewGuid() };

        Assert.IsFalse(ShowPlayerPlan.RepeatsScene(ShowId, scene, ShowId, scene, redraw: true));
    }

    private static ShowVideoMount Mount(string host, string url, bool loop) => new(host, url, 1, loop, "cover", false, 0);

    [TestMethod]
    public void KeepPlaying_OnARepeat_KeepsLoopingVideos_AndRestartsPlayOnceOnes()
    {
        List<ShowVideoMount> videos = [Mount("a", "/a", loop: true), Mount("b", "/b", loop: false)];

        List<ShowVideoMount> kept = ShowPlayerPlan.KeepPlaying(videos, videos, repeats: true);

        Assert.IsTrue(kept[0].Keep);
        Assert.IsFalse(kept[1].Keep);
    }

    [TestMethod]
    public void KeepPlaying_ForAHeldCopy_KeepsOnlyTheSameVideoInTheSamePlace()
    {
        List<ShowVideoMount> playing = [Mount("a", "/a", loop: false), Mount("b", "/b", loop: true)];
        List<ShowVideoMount> videos = [Mount("a", "/a", loop: false), Mount("b", "/other", loop: true), Mount("c", "/a", loop: true)];

        List<ShowVideoMount> kept = ShowPlayerPlan.KeepPlaying(videos, playing, repeats: false);

        Assert.IsTrue(kept[0].Keep);
        Assert.IsFalse(kept[1].Keep);
        Assert.IsFalse(kept[2].Keep);
    }
}
