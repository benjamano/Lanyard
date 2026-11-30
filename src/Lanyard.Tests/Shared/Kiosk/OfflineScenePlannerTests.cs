using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Shared.Kiosk;

[TestClass]
public class OfflineScenePlannerTests
{
    private static readonly Guid Video = Guid.NewGuid();
    private static readonly Guid Picture = Guid.NewGuid();

    private static KioskOfflineSceneDTO Text(string name) => new() { Name = name, Layers = [new() { Kind = "text", Text = name }] };

    [TestMethod]
    public void MediaFiles_UsesTheMediaList_ForTheScenePlayer()
    {
        KioskOfflineManifestDTO manifest = new()
        {
            Format = KioskOfflineFormats.Scenes,
            Media = [new() { FileId = Picture, SizeBytes = 10, FileName = $"{Picture:N}.png" }, new() { FileId = Picture, SizeBytes = 10, FileName = $"{Picture:N}.png" }],
            Displays = [new() { Steps = [new() { VideoFileId = Video, VideoSizeBytes = 99 }] }],
        };

        Assert.AreEqual(Picture, OfflineCachePlanner.MediaFiles(manifest).Single().FileId);
    }

    [TestMethod]
    public void MediaFiles_FromAnOlderServer_IsEachStepsVideo()
    {
        KioskOfflineManifestDTO manifest = new() { Displays = [new() { Steps = [new() { VideoFileId = Video, VideoSizeBytes = 99 }, new() { VideoFileId = Video, VideoSizeBytes = 99 }] }] };

        KioskOfflineMediaDTO file = OfflineCachePlanner.MediaFiles(manifest).Single();

        Assert.AreEqual($"{Video:N}.mp4", file.FileName);
        Assert.AreEqual(99, file.SizeBytes);
    }

    [TestMethod]
    public void PlayableScenes_DropsASceneWhoseVideoIsNotCached_AndTheHeldCopyAfterIt()
    {
        KioskOfflineDisplayDTO display = new()
        {
            Scenes =
            [
                Text("First"),
                new() { Name = "Video", BackgroundVideoId = Video },
                new() { Name = "Held", BackgroundVideoId = Video, Hold = true },
                Text("Last"),
            ],
        };

        CollectionAssert.AreEqual(new[] { "First", "Last" }, OfflineCachePlanner.PlayableScenes(display, new HashSet<Guid>()).Select(s => s.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "First", "Video", "Held", "Last" }, OfflineCachePlanner.PlayableScenes(display, new HashSet<Guid> { Video }).Select(s => s.Name).ToArray());
    }

    [TestMethod]
    public void PlayableScenes_KeepsASceneThatCarriesOnADroppedScenesVideo_WhenItsOwnFilesAreCached()
    {
        Guid other = Guid.NewGuid();
        KioskOfflineDisplayDTO display = new()
        {
            Scenes =
            [
                new() { Name = "Two videos", BackgroundVideoId = Video, Layers = [new() { Kind = "video", FileIds = [other] }] },
                new() { Name = "Carries on", BackgroundVideoId = Video, ContinueBackground = true, Layers = [new() { Kind = "text", Text = "Hi" }] },
            ],
        };

        CollectionAssert.AreEqual(new[] { "Carries on" }, OfflineCachePlanner.PlayableScenes(display, new HashSet<Guid> { Video }).Select(s => s.Name).ToArray());
    }

    [TestMethod]
    public void PlayableScenes_KeepsASceneWithAMissingPicture_UnlessThePictureWasAllItHad()
    {
        KioskOfflineDisplayDTO display = new()
        {
            Scenes =
            [
                new() { Name = "Picture and text", Layers = [new() { Kind = "image", FileIds = [Picture] }, new() { Kind = "text", Text = "Hi" }] },
                new() { Name = "Only a picture", Layers = [new() { Kind = "image", FileIds = [Picture] }] },
                new() { Name = "Picture background", BackgroundImageId = Picture },
            ],
        };

        CollectionAssert.AreEqual(new[] { "Picture and text" }, OfflineCachePlanner.PlayableScenes(display, new HashSet<Guid>()).Select(s => s.Name).ToArray());
        Assert.AreEqual(3, OfflineCachePlanner.PlayableScenes(display, new HashSet<Guid> { Picture }).Count);
    }

    [TestMethod]
    public void Plan_DownloadsPicturesUnderTheirOwnNames()
    {
        KioskOfflineManifestDTO manifest = new()
        {
            Format = KioskOfflineFormats.Scenes,
            Media = [new() { FileId = Picture, SizeBytes = 10, FileName = $"{Picture:N}.png" }, new() { FileId = Video, SizeBytes = 100, FileName = $"{Video:N}.mp4" }],
        };

        OfflineCachePlanner.CachePlan plan = OfflineCachePlanner.Plan(manifest, new Dictionary<Guid, long> { [Video] = 100 }, 50);

        Assert.AreEqual($"{Picture:N}.png", plan.ToDownload.Single().FileName);
        CollectionAssert.AreEqual(new[] { Video }, plan.DoesNotFit.ToArray());
        CollectionAssert.AreEqual(new[] { Video }, plan.ToDelete.ToArray(), "A video that no longer fits is freed.");
    }

    [TestMethod]
    public void FileNames_RoundTripTheirId_AndIgnoreEverythingElse()
    {
        Guid id = Guid.NewGuid();

        Assert.AreEqual($"{id:N}.jpg", KioskOfflineMedia.FileName(id, "image/jpeg"));
        Assert.AreEqual($"{id:N}.mp4", KioskOfflineMedia.FileName(id, "video/webm"));
        Assert.AreEqual($"{id:N}.bin", KioskOfflineMedia.FileName(id, null));
        Assert.AreEqual(id, KioskOfflineMedia.FileIdOf($"{id:N}.jpg"));
        Assert.IsNull(KioskOfflineMedia.FileIdOf("manifest.json"));
        Assert.IsNull(KioskOfflineMedia.FileIdOf($"{id:N}.mp4.tmp"));
    }

    [TestMethod]
    public void VideoEndWait_WaitsForTheLengthPlusGrace_OrLongForAnUnknownLength()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(120) + OfflineVideoEndWait.EndGrace, OfflineVideoEndWait.AfterLoaded(120));
        Assert.AreEqual(OfflineVideoEndWait.UnknownLengthTimeout, OfflineVideoEndWait.AfterLoaded(-1));
        Assert.AreEqual(OfflineVideoEndWait.UnknownLengthTimeout, OfflineVideoEndWait.AfterLoaded(double.NaN));
    }
}
