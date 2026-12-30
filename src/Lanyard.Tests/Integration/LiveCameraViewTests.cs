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
    private const string NetworkBlocked = "The camera is on, but its picture can't get through the network.";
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
        await stage.BrowserSaysAsync("OnViewerConnected", first);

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
        await stage.ConnectAsync(first);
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

    // The camera's page is there and offers its picture, but the network lets no video through.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_NetworkBlocksVideo_TriesOnceMoreThenSaysSo()
    {
        List<bool> live = [];
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First", live.Add));
        await stage.AskedAsync("First");

        await stage.AnswerAsync(stage.Asks[0]);
        await stage.OfferAsync(stage.Asks[0]);
        Assert.IsTrue(stage.ShowsStarting(), "A black picture, before anything got through.");

        await stage.BrowserSaysAsync("OnViewerConnectionLost", stage.Asks[0]);
        await stage.EndWaitAsync(1);
        await stage.AnswerAsync(stage.Asks[1]);
        await stage.OfferAsync(stage.Asks[1]);
        await stage.BrowserSaysAsync("OnViewerConnectionLost", stage.Asks[1]);

        Assert.IsTrue(stage.Says(NetworkBlocked), "It went on trying without a word.");
        Assert.IsFalse(live.Contains(true), "It said it was live.");
    }

    // Either end can be the first to give up on the connection.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_CamerasEndGivesUpOnTheNetworkFirst_SaysTheSame()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        await stage.AskedAsync("First");

        for (int attempt = 0; attempt < 2; attempt++)
        {
            CameraStage.Ask ask = stage.Asks[attempt];
            await stage.AnswerAsync(ask);
            await stage.OfferAsync(ask);
            await ask.Viewer.SessionEndedAsync(ask.SessionId, "The WebRTC connection failed.");
            await stage.SettleAsync();

            if (attempt == 0)
            {
                await stage.EndWaitAsync(1);
            }
        }

        Assert.IsTrue(stage.Says(NetworkBlocked));
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_NothingGetsThroughInTime_SaysWhetherTheCameraStarted()
    {
        await using CameraStage<LiveCameraView> started = new(_factory, Kiosk);
        await started.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await started.AskedAsync("First");
        await started.AnswerAsync(first);
        await started.OfferAsync(first);
        await started.EndWaitAsync(0);
        Assert.IsTrue(started.ShowsStarting(), "A slow camera was cut off just as it was connecting.");
        await started.EndWaitAsync(1);

        await using CameraStage<LiveCameraView> silent = new(_factory, Kiosk);
        await silent.ShowAsync(ViewOf("First"));
        await silent.AnswerAsync(await silent.AskedAsync("First"));
        await silent.EndWaitAsync(0);

        Assert.IsTrue(started.Says(NetworkBlocked));
        Assert.IsTrue(silent.Says("The kiosk's camera didn't respond."));
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_DropsAfterItsPictureTwice_DoesNotBlameTheNetwork()
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        await stage.GoLiveAsync(await stage.AskedAsync("First"));
        await stage.BrowserSaysAsync("OnViewerConnectionLost", stage.Asks[0]);
        await stage.EndWaitAsync(1);

        // It never offers its picture this time.
        await stage.AnswerAsync(stage.Asks[1]);
        await stage.Asks[1].Viewer.SessionEndedAsync(stage.Asks[1].SessionId, "Video source disconnected.");
        await stage.SettleAsync();

        Assert.IsTrue(stage.Says("Video source disconnected."));
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_NetworkBlocksVideo_KeepsSayingSoWhileItTries()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        await stage.AskedAsync("First");
        await stage.AnswerAsync(stage.Asks[0]);
        await stage.OfferAsync(stage.Asks[0]);
        await stage.BrowserSaysAsync("OnViewerConnectionLost", stage.Asks[0]);
        Assert.IsTrue(stage.Says(NetworkBlocked));

        await stage.EndWaitAsync(0);
        await stage.AnswerAsync(stage.Asks[1]);
        await stage.OfferAsync(stage.Asks[1]);
        Assert.IsTrue(stage.Says(NetworkBlocked), "The screen went black again, though nothing has got through.");

        await stage.BrowserSaysAsync("OnViewerConnected", stage.Asks[1]);
        Assert.IsFalse(stage.ShowsMessage(), "The message is still there over the picture.");
    }

    // The camera's page can go quiet after its picture has arrived, and only the call that started it
    // finds out. Its connection can carry on playing sound.
    [TestMethod]
    [Timeout(TestTimeout)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task View_StartFailsAfterItsPictureArrived_ClosesItsConnection(bool throws)
    {
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ConnectAsync(first);

        await FailAsync(stage, first, throws);

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}", "Its sound is still playing behind the message.");
        Assert.IsFalse(stage.ShowsPicture());
        Assert.IsFalse(stage.ShowsStarting());
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FullScreen_StartFailsAfterItsPictureArrived_ClosesItsConnection(bool throws)
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ConnectAsync(first);

        await FailAsync(stage, first, throws);

        CollectionAssert.Contains(stage.Browser.Calls, $"videoViewer.stop {first.SessionId}", "Its sound is still playing behind the message.");
        Assert.IsTrue(stage.ShowsMessage());

        await stage.EndWaitAsync(0);
        Assert.AreEqual(2, stage.Asks.Count, "The camera was never asked for again.");
    }

    // The picture arrives and drops before the call that asked for it has been answered.
    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task View_DropsBeforeItsStartIsAnswered_StopsSayingLiveAndTriesAgain()
    {
        List<bool> live = [];
        await using CameraStage<LiveCameraView> stage = new(_factory, Kiosk);
        await stage.ShowAsync(ViewOf("First", live.Add));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ConnectAsync(first);
        Assert.IsTrue(live.LastOrDefault());

        await stage.BrowserSaysAsync("OnViewerConnectionLost", first);
        Assert.IsFalse(stage.ShowsPicture(), "A black box, still marked live.");
        Assert.IsFalse(live.LastOrDefault());

        await stage.EndWaitAsync(1);
        await stage.GoLiveAsync(stage.Asks[1]);

        // The first start's answer comes at last, and mustn't matter.
        await FailAsync(stage, first, throws: false);
        Assert.IsTrue(stage.ShowsPicture());
        CollectionAssert.DoesNotContain(stage.Browser.Calls, $"videoViewer.stop {stage.Asks[1].SessionId}");
    }

    [TestMethod]
    [Timeout(TestTimeout)]
    public async Task FullScreen_DropsBeforeItsStartIsAnswered_SaysSoAndTriesAgain()
    {
        await using CameraStage<KioskLiveCaptureTemplate> stage = new(_factory, Kiosk);
        await stage.ShowAsync(FullScreen("First"));
        CameraStage.Ask first = await stage.AskedAsync("First");
        await stage.ConnectAsync(first);

        await stage.BrowserSaysAsync("OnViewerConnectionLost", first);
        Assert.IsTrue(stage.ShowsMessage(), "A black screen, with nothing to say why.");

        await stage.EndWaitAsync(0);
        await stage.GoLiveAsync(stage.Asks[1]);

        await FailAsync(stage, first, throws: false);
        Assert.IsFalse(stage.ShowsMessage(), "The first start's error is showing over the picture.");
        CollectionAssert.DoesNotContain(stage.Browser.Calls, $"videoViewer.stop {stage.Asks[1].SessionId}");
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

    private static async Task FailAsync<T>(CameraStage<T> stage, CameraStage.Ask ask, bool throws) where T : IComponent
    {
        if (throws)
        {
            ask.Answer.SetException(new InvalidOperationException("The server let go of it."));
        }
        else
        {
            ask.Answer.SetResult(Result<Guid>.Fail("The video publisher is no longer reachable."));
        }

        await stage.SettleAsync();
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
