using Lanyard.App.Components.Clients;
using Lanyard.App.Components.Kiosk.Templates;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Microsoft.AspNetCore.Components;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Changing camera while the last one is still starting, or still being tidied up. Either can take a
// minute when a page at the other end has gone, and whichever camera was picked last must win.
[TestClass]
public class LiveCameraViewTests
{
    private const int TestTimeout = 60_000;
    private static readonly Guid Kiosk = Guid.NewGuid();
    private static CustomWebApplicationFactory _factory = null!;

    [ClassInitialize]
    public static void StartHost(TestContext _)
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
    }

    [ClassCleanup]
    public static void StopHost() => _factory.Dispose();

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_CameraThatNeverResponded_LeavesTheNextOnesPictureAlone()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        TaskCompletionSource tidied = stage.HoldEnd(first);
        await stage.AnswerAsync(first);
        await stage.EndWaitAsync(0);

        await stage.ShowAsync(ViewOf("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));
        Assert.IsTrue(stage.ShowsPicture(), "The second camera's picture never started.");

        tidied.SetResult();
        await stage.SettleAsync();

        Assert.IsTrue(stage.ShowsPicture(), "The first camera's \"didn't respond\" replaced the second one's picture.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_CameraThatNeverResponded_SaysSoBeforeTidyingUp()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        stage.HoldEnd(first);
        await stage.AnswerAsync(first);

        await stage.EndWaitAsync(0);

        Assert.IsFalse(stage.ShowsStarting(), "Still \"Starting camera…\" after giving up on it.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ChangedTwiceWhileTheFirstIsTidiedUp_KeepsTheLastOnesPicture()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        TaskCompletionSource tidied = stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        await stage.ShowAsync(ViewOf("Second"));
        await stage.ShowAsync(ViewOf("Third"));
        await stage.GoLiveAsync(await stage.AskedAsync("Third"));

        tidied.SetResult();
        await stage.SettleAsync();

        Assert.IsTrue(stage.ShowsPicture(), "The second camera's start took the third one's picture away.");
        Assert.AreEqual(2, stage.Asks.Count, "Only the first and third cameras should have been asked for.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ReplacedStartThatFailsLate_LeavesTheNextOnesPictureAlone()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        TaskCompletionSource loading = stage.Browser.HoldNext("import");
        await stage.ShowAsync(ViewOf("First"));

        await stage.ShowAsync(ViewOf("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));

        loading.SetException(new TaskCanceledException());
        await stage.SettleAsync();

        Assert.IsTrue(stage.ShowsPicture(), "The first start's failure replaced the second camera's picture.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_LateOfferFromAReplacedStart_IsNotTakenForTheNewCamera()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ShowAsync(ViewOf("Second"));
        await stage.AskedAsync("Second");

        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");
        await stage.AnswerAsync(first);

        Assert.IsTrue(stage.ShowsStarting(), "The first camera's offer counted as the second one starting.");

        // The second one never responds, and that has to show.
        await stage.EndWaitAsync(1);
        Assert.IsFalse(stage.ShowsStarting());
        Assert.IsFalse(stage.ShowsPicture(), "A black box, with nothing to say the camera didn't respond.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ReplacedWhileLoading_AsksForTheNewCameraOnce()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        TaskCompletionSource loading = stage.Browser.HoldNext("import");
        await stage.ShowAsync(ViewOf("First"));
        await stage.ShowAsync(ViewOf("Second"));
        await stage.AskedAsync("Second");

        loading.SetResult();
        await stage.SettleAsync();

        Assert.AreEqual(1, stage.Asks.Count);
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ReplacedWhileLoading_AsksForTheNewCameraOnce()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        TaskCompletionSource loading = stage.Browser.HoldNext("videoViewer.getTargetDimensions");
        await stage.ShowAsync(FullScreen("First"));
        await stage.ShowAsync(FullScreen("Second"));
        await stage.AskedAsync("Second");

        loading.SetResult();
        await stage.SettleAsync();

        Assert.AreEqual(1, stage.Asks.Count);
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_TakenAwayWhileStarting_ClosesItsConnection()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");

        await stage.RemoveAsync();

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_FailsWhileStarting_ClosesItsConnection()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");

        await first.Viewer.SessionEndedAsync(first.SessionId, "The camera stopped.");

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ReplacedStart_ClosesItsConnection()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");

        await stage.ShowAsync(FullScreen("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));
        await stage.AnswerAsync(first);

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_LateOfferFromAReplacedStart_IsRefused()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ShowAsync(FullScreen("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));

        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");

        CollectionAssert.DoesNotContain(stage.Browser.Calls, $"videoViewer.receiveOffer {first.SessionId}", "The first camera took over the second one's screen.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ChangedTwiceWhileTheFirstIsTidiedUp_StartsTheLastOneOnce()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        TaskCompletionSource tidied = stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        await stage.ShowAsync(FullScreen("Second"));
        await stage.ShowAsync(FullScreen("Third"));
        await stage.GoLiveAsync(await stage.AskedAsync("Third"));

        tidied.SetResult();
        await stage.SettleAsync();

        Assert.AreEqual(1, stage.Asks.Count(x => x.Camera == "Third"), "The third camera was started twice.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ReplacedStartThatFailsLate_ShowsNoErrorOverTheNextOne()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        TaskCompletionSource loading = stage.Browser.HoldNext("import");
        await stage.ShowAsync(FullScreen("First"));

        await stage.ShowAsync(FullScreen("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));

        loading.SetException(new TaskCanceledException());
        await stage.SettleAsync();

        Assert.IsFalse(stage.ShowsMessage(), "The first start's error is showing over the second camera.");
    }

    private static Dictionary<string, object?> ViewOf(string camera) => new()
    {
        [nameof(LiveCameraView.SourceClientId)] = Kiosk,
        [nameof(LiveCameraView.DeviceName)] = camera
    };

    private static Dictionary<string, object?> FullScreen(string camera) => new()
    {
        [nameof(KioskLiveCaptureTemplate.ElementKey)] = "layer",
        [nameof(KioskLiveCaptureTemplate.ClientId)] = Kiosk,
        [nameof(KioskLiveCaptureTemplate.ViewerToken)] = "token",
        [nameof(KioskLiveCaptureTemplate.VideoDevice)] = VideoDeviceParameterValue.Format(Kiosk, camera)
    };
}
