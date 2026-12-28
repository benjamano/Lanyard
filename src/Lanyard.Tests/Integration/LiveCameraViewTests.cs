using Lanyard.App.Components.Clients;
using Lanyard.App.Components.Kiosk.Templates;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Microsoft.AspNetCore.Components;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Changing camera while the last one is still starting, or still being tidied up. Either can take a
// minute when a page at either end has gone, and whichever camera was picked last must win.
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
        TaskCompletionSource tidied = stage.Browser.HoldNext("videoViewer.stop");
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
        stage.Browser.HoldNext("videoViewer.stop");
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
        TaskCompletionSource tidied = stage.Browser.HoldNext("videoViewer.stop");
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
        TaskCompletionSource tidied = stage.Browser.HoldNext("videoViewer.stop");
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

    // The camera's page has gone, so telling it to stop takes a minute.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ChangedFromACameraWhosePageHasGone_AsksForTheNewOneStraightAway()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        await stage.ShowAsync(ViewOf("Second"));

        await stage.GoLiveAsync(await stage.AskedAsync("Second"));
        Assert.IsTrue(stage.ShowsPicture());
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ChangedFromACameraWhosePageHasGone_AsksForTheNewOneStraightAway()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        await stage.ShowAsync(FullScreen("Second"));

        await stage.AskedAsync("Second");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_CameraDropsJustBeforeItsWaitEnds_StillRetries()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.GoLiveAsync(first);

        await first.Viewer.SessionEndedAsync(first.SessionId, "Video source disconnected.");
        await stage.EndWaitAsync(0);
        Assert.IsTrue(stage.ShowsStarting(), "It said the camera didn't respond, though it had only dropped.");

        await stage.EndWaitAsync(1);
        Assert.AreEqual(2, stage.Asks.Count, "The camera was never asked for again.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ChangedWhileReplyingToTheLastCamera_IsNotCalledLive()
    {
        List<bool> live = [];
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First", live.Add));
        CameraStage.Ask first = await stage.AskedAsync("First");
        TaskCompletionSource replied = stage.HoldReply(first);
        await stage.AnswerAsync(first);
        Task offer = first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");
        await stage.SettleAsync();

        await stage.ShowAsync(ViewOf("Second", live.Add));
        replied.SetResult();
        await offer;
        await stage.SettleAsync();

        Assert.IsTrue(stage.ShowsStarting());
        Assert.IsFalse(live.LastOrDefault(), "It says it's live while the second camera is still starting.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_ChangedWhileLive_StopsSayingLiveBeforeTidyingUp()
    {
        List<bool> live = [];
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First", live.Add));
        await stage.GoLiveAsync(await stage.AskedAsync("First"));
        Assert.IsTrue(live.LastOrDefault());

        stage.Browser.HoldNext("videoViewer.stop");
        await stage.ShowAsync(ViewOf("Second", live.Add));

        Assert.IsTrue(stage.ShowsStarting());
        Assert.IsFalse(live.LastOrDefault());
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_TakenAwayWhileStarting_ClosesItsConnection()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");

        await stage.RemoveAsync();

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_OldCameraTidiedUpLate_LeavesTheNewOneRunning()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");
        TaskCompletionSource tidied = stage.Browser.HoldNext("videoViewer.stop");

        await stage.ShowAsync(ViewOf("Second"));
        await stage.ShowAsync(ViewOf("Third"));
        CameraStage.Ask third = await stage.AskedAsync("Third");
        await stage.GoLiveAsync(third);
        tidied.SetResult();
        await stage.SettleAsync();

        CollectionAssert.DoesNotContain(stage.Browser.Calls, $"videoViewer.stop {third.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_OldCameraTidiedUpLate_LeavesTheNewOneRunning()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");
        TaskCompletionSource tidied = stage.Browser.HoldNext("videoViewer.stop");

        await stage.ShowAsync(FullScreen("Second"));
        await stage.ShowAsync(FullScreen("Third"));
        CameraStage.Ask third = await stage.AskedAsync("Third");
        await stage.GoLiveAsync(third);
        tidied.SetResult();
        await stage.SettleAsync();

        CollectionAssert.DoesNotContain(stage.Browser.Calls, $"videoViewer.stop {third.SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_FailsAfterItsPictureArrived_IsNotCalledLive()
    {
        List<bool> live = [];
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First", live.Add));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await first.Viewer.ReceiveOfferAsync(first.SessionId, "offer");
        Assert.IsTrue(live.LastOrDefault());

        first.Answer.SetResult(Result<Guid>.Fail("Video source disconnected."));
        await stage.SettleAsync();

        Assert.IsFalse(stage.ShowsPicture());
        Assert.IsFalse(live.LastOrDefault(), "It says it's live under the camera's error.");
    }

    // The camera's kiosk loses power: this page's browser notices within seconds, but telling the
    // camera's page to stop takes a minute.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_CameraLosesPower_TakesItsLastPictureAwayStraightAway()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        _ = stage.Component.OnViewerConnectionLost(first.SessionId);
        await stage.SettleAsync();

        Assert.IsFalse(stage.ShowsPicture(), "The camera's last picture is still up.");
        Assert.IsTrue(stage.ShowsStarting());

        await stage.EndWaitAsync(1);
        Assert.AreEqual(2, stage.Asks.Count, "The camera was never asked for again.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_CameraLosesPower_TakesItsLastPictureAwayStraightAway()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        stage.HoldEnd(first);
        await stage.GoLiveAsync(first);

        _ = stage.Component.OnViewerConnectionLost(first.SessionId);
        await stage.SettleAsync();

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}", "The camera's last picture is still up.");
        Assert.IsTrue(stage.ShowsMessage());
    }

    // Without its viewer token, a full-screen camera is opened by the page itself.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_OpenedHereAndFailsLate_ShowsNoErrorOverTheNextOne()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        TaskCompletionSource opening = stage.Browser.HoldNext("startLiveCapture");
        await stage.ShowAsync(FullScreen("First", token: null));
        await stage.ShowAsync(FullScreen("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));

        opening.SetResult();
        await stage.SettleAsync();

        Assert.IsFalse(stage.ShowsMessage(), "The first camera's error is showing over the second one.");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_ReplacedBeforeItWasOpenedHere_IsNeverOpened()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        TaskCompletionSource loading = stage.Browser.HoldNext("import");
        await stage.ShowAsync(FullScreen("First", token: null));
        await stage.ShowAsync(FullScreen("Second"));
        await stage.GoLiveAsync(await stage.AskedAsync("Second"));

        loading.SetResult();
        await stage.SettleAsync();

        CollectionAssert.DoesNotContain(stage.Browser.Calls, "startLiveCapture");
    }

    private static Dictionary<string, object?> ViewOf(string camera, Action<bool>? live = null) => new()
    {
        [nameof(LiveCameraView.SourceClientId)] = Kiosk,
        [nameof(LiveCameraView.DeviceName)] = camera,
        [nameof(LiveCameraView.OnLiveChanged)] = new EventCallback<bool>(null, live)
    };

    private static Dictionary<string, object?> FullScreen(string camera, string? token = "token") => new()
    {
        [nameof(KioskLiveCaptureTemplate.ElementKey)] = "layer",
        [nameof(KioskLiveCaptureTemplate.ClientId)] = Kiosk,
        [nameof(KioskLiveCaptureTemplate.ViewerToken)] = token,
        [nameof(KioskLiveCaptureTemplate.VideoDevice)] = VideoDeviceParameterValue.Format(Kiosk, camera)
    };
}
