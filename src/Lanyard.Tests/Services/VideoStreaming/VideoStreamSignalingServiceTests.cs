using System;
using System.Threading;
using System.Threading.Tasks;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DTO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.VideoStreaming
{
    [TestClass]
    public class VideoStreamSignalingServiceTests
    {
        private Mock<IClientService> _clientServiceMock = default!;
        private VideoStreamTokenService _tokenService = default!;
        private VideoStreamSignalingService _service = default!;
        private Mock<IKioskEventLog> _events = default!;
        private HeldTime _time = default!;

        [TestInitialize]
        public void Setup()
        {
            _clientServiceMock = new Mock<IClientService>();

            Mock<IServiceProvider> providerMock = new();
            providerMock.Setup(p => p.GetService(typeof(IClientService))).Returns(_clientServiceMock.Object);

            Mock<IServiceScope> scopeMock = new();
            scopeMock.Setup(s => s.ServiceProvider).Returns(providerMock.Object);

            Mock<IServiceScopeFactory> scopeFactoryMock = new();
            scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

            _events = new Mock<IKioskEventLog>();
            _tokenService = new VideoStreamTokenService();
            _time = new HeldTime();
            _service = new VideoStreamSignalingService(scopeFactoryMock.Object, _tokenService, _events.Object, Mock.Of<ILogger<VideoStreamSignalingService>>(), _time);
        }

        private static Mock<IVideoPublisherHandle> CreatePublisherMock(Guid clientId)
        {
            Mock<IVideoPublisherHandle> publisherMock = new();
            publisherMock.SetupGet(p => p.ClientId).Returns(clientId);
            return publisherMock;
        }

        private void RegisterPublisherWithToken(IVideoPublisherHandle publisher)
        {
            string token = _tokenService.IssuePublisherToken(publisher.ClientId);
            Assert.IsTrue(_service.RegisterPublisher(publisher, token));
        }

        private Task<Result<Guid>> CreateSessionAsync(Guid sourceClientId, Guid viewingClientId, IVideoViewerHandle viewer)
        {
            string viewerToken = _tokenService.IssueViewerToken(viewingClientId);
            return _service.CreateSessionAsync(sourceClientId, viewingClientId, viewerToken, "Webcam 1", false, 1920, 1080, viewer, CancellationToken.None);
        }

        [TestMethod]
        public async Task TheCamerasKiosk_IsToldOfALostPicture_ButNotOfAViewerLeaving()
        {
            Guid clientId = Guid.NewGuid();
            Mock<IVideoPublisherHandle> publisher = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(publisher.Object);

            await _service.EndSessionAsync((await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>())).Data);
            _events.Verify(x => x.CameraLost(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);

            Result<Guid> second = await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            await _service.PublisherReportSessionErrorAsync(second.Data, "device lost");
            _events.Verify(x => x.CameraLost(clientId, "Webcam 1"), Times.Once);

            await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _service.UnregisterPublisher(publisher.Object);
            _events.Verify(x => x.CameraLost(clientId, "Webcam 1"), Times.Exactly(2));
            _events.Verify(x => x.CameraBack(clientId, "Webcam 1"), Times.Exactly(3));
        }

        [TestMethod]
        public async Task CreateSessionAsync_WithRegisteredPublisher_StartsSession()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            Mock<IVideoViewerHandle> viewerMock = new();

            RegisterPublisherWithToken(publisherMock.Object);

            string viewerToken = _tokenService.IssueViewerToken(viewingClientId);
            Result<Guid> result = await _service.CreateSessionAsync(clientId, viewingClientId, viewerToken, "Webcam 1", true, 1920, 1080, viewerMock.Object, CancellationToken.None);

            Assert.IsTrue(result.Success, result.Error);
            publisherMock.Verify(p => p.StartSessionAsync(result.Data, "Webcam 1", true, 1920, 1080), Times.Once);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never,
                "No launch command should be sent when a publisher is already registered.");
        }

        [TestMethod]
        public async Task CreateSessionAsync_InvalidViewerToken_FailsWithoutLaunchingPublisher()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Result<Guid> result = await _service.CreateSessionAsync(clientId, viewingClientId, "forged-token", "Webcam 1", false, 1920, 1080, new Mock<IVideoViewerHandle>().Object, CancellationToken.None);

            Assert.IsFalse(result.Success);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never,
                "An unauthorised viewer must never cause a source camera to be activated.");
        }

        [TestMethod]
        public void RegisterPublisher_InvalidToken_IsRejected()
        {
            Guid clientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);

            bool registered = _service.RegisterPublisher(publisherMock.Object, "forged-token");

            Assert.IsFalse(registered);
        }

        [TestMethod]
        public async Task RegisterPublisher_TokenForDifferentClient_IsRejected()
        {
            Guid clientId = Guid.NewGuid();
            Guid otherClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);

            // A token issued for another client must not authorise this publisher.
            string otherToken = _tokenService.IssuePublisherToken(otherClientId);

            bool registered = _service.RegisterPublisher(publisherMock.Object, otherToken);

            Assert.IsFalse(registered);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
            await Task.CompletedTask;
        }

        [TestMethod]
        public async Task CreateSessionAsync_PublisherRegistersAfterStartCommand_CompletesSession()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            Mock<IVideoViewerHandle> viewerMock = new();

            // The service issues the publisher token and passes it to the client; the publisher
            // registers with exactly that token.
            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => _service.RegisterPublisher(publisherMock.Object, token))
                .ReturnsAsync(Result<bool>.Ok(true));

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, viewerMock.Object);

            Assert.IsTrue(result.Success, result.Error);
            publisherMock.Verify(p => p.StartSessionAsync(result.Data, "Webcam 1", false, 1920, 1080), Times.Once);
        }

        [TestMethod]
        public async Task CreateSessionAsync_OfflineClient_FailsFast()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .ReturnsAsync(Result<bool>.Fail("Client has no active connection."));

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId), "No session should exist after a failed launch request.");
        }

        [TestMethod]
        public async Task CreateSessionAsync_CancelledWhileWaiting_FailsWithoutLeakingSession()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .ReturnsAsync(Result<bool>.Ok(true));

            using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(100));

            string viewerToken = _tokenService.IssueViewerToken(viewingClientId);
            Result<Guid> result = await _service.CreateSessionAsync(clientId, viewingClientId, viewerToken, "Webcam 1", false, 1920, 1080, new Mock<IVideoViewerHandle>().Object, cts.Token);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task CreateSessionAsync_PublisherThrowsOnStart_FailsAndDeregistersPublisher()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            publisherMock
                .Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .ThrowsAsync(new InvalidOperationException("Circuit gone"));

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task SignalingForwards_OfferAnswerAndIce_ToTheCorrectPeer()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            Mock<IVideoViewerHandle> viewerMock = new();

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> sessionResult = await CreateSessionAsync(clientId, viewingClientId, viewerMock.Object);
            Guid sessionId = sessionResult.Data;

            await _service.PublisherSendOfferAsync(sessionId, "offer-sdp");
            viewerMock.Verify(v => v.ReceiveOfferAsync(sessionId, "offer-sdp"), Times.Once);

            await _service.ViewerSendAnswerAsync(sessionId, "answer-sdp");
            publisherMock.Verify(p => p.ReceiveAnswerAsync(sessionId, "answer-sdp"), Times.Once);

            await _service.PublisherSendIceCandidateAsync(sessionId, "pub-candidate");
            viewerMock.Verify(v => v.ReceiveIceCandidateAsync(sessionId, "pub-candidate"), Times.Once);

            await _service.ViewerSendIceCandidateAsync(sessionId, "viewer-candidate");
            publisherMock.Verify(p => p.ReceiveIceCandidateAsync(sessionId, "viewer-candidate"), Times.Once);
        }

        [TestMethod]
        public async Task EndSessionAsync_IsIdempotent_AndNotifiesPublisherOnce()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> sessionResult = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);
            Guid sessionId = sessionResult.Data;

            await _service.EndSessionAsync(sessionId);
            await _service.EndSessionAsync(sessionId);

            publisherMock.Verify(p => p.EndSessionAsync(sessionId), Times.Once);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task UnregisterPublisher_NotifiesViewersAndClearsSessions()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            Mock<IVideoViewerHandle> viewerMock = new();

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> sessionResult = await CreateSessionAsync(clientId, viewingClientId, viewerMock.Object);
            Guid sessionId = sessionResult.Data;

            _service.UnregisterPublisher(publisherMock.Object);

            viewerMock.Verify(v => v.SessionEndedAsync(sessionId, "Video source disconnected."), Times.Once);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task UnregisterPublisher_StaleInstance_DoesNotEvictNewerRegistration()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> oldPublisherMock = CreatePublisherMock(clientId);
            Mock<IVideoPublisherHandle> newPublisherMock = CreatePublisherMock(clientId);

            RegisterPublisherWithToken(oldPublisherMock.Object);
            RegisterPublisherWithToken(newPublisherMock.Object);

            // The old page's circuit disposes after the relaunched page registered.
            _service.UnregisterPublisher(oldPublisherMock.Object);

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);

            Assert.IsTrue(result.Success, "The newer publisher registration should still serve sessions.");
            newPublisherMock.Verify(p => p.StartSessionAsync(It.IsAny<Guid>(), "Webcam 1", false, 1920, 1080), Times.Once);
        }

        [TestMethod]
        public async Task PublisherReportSessionErrorAsync_NotifiesViewerAndRemovesSession()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            Mock<IVideoViewerHandle> viewerMock = new();

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> sessionResult = await CreateSessionAsync(clientId, viewingClientId, viewerMock.Object);
            Guid sessionId = sessionResult.Data;

            await _service.PublisherReportSessionErrorAsync(sessionId, "Camera in use.");

            viewerMock.Verify(v => v.SessionEndedAsync(sessionId, "Camera in use."), Times.Once);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task CreateSessionAsync_PublisherFailsDuringStart_ReturnsThePublishersError()
        {
            // The publisher page reports a camera that won't open before StartSessionAsync
            // returns, so the viewer doesn't know the session id yet. The error must come back
            // from CreateSession instead of being lost while the viewer waits for an offer.
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            publisherMock
                .Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns((Guid sessionId, string _, bool _, int _, int _) =>
                    _service.PublisherReportSessionErrorAsync(sessionId, "Could not start video source"));

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);

            Assert.IsFalse(result.Success);
            // The browser's raw wording is swapped for one that says what to check.
            StringAssert.Contains(result.Error, "capture card");
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task CreateSessionAsync_PublisherDisconnectsDuringStart_Fails()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            publisherMock
                .Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(() =>
                {
                    _service.UnregisterPublisher(publisherMock.Object);
                    return Task.CompletedTask;
                });

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> result = await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object);

            Assert.IsFalse(result.Success);
            Assert.AreEqual("Video source disconnected.", result.Error);
        }

        [TestMethod]
        public async Task ThrowingViewer_EndsItsSessionWithoutBreakingOthers()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);

            Mock<IVideoViewerHandle> throwingViewerMock = new();
            throwingViewerMock
                .Setup(v => v.ReceiveOfferAsync(It.IsAny<Guid>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("Circuit gone"));

            Mock<IVideoViewerHandle> healthyViewerMock = new();

            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> throwingSession = await CreateSessionAsync(clientId, viewingClientId, throwingViewerMock.Object);
            Result<Guid> healthySession = await CreateSessionAsync(clientId, viewingClientId, healthyViewerMock.Object);

            await _service.PublisherSendOfferAsync(throwingSession.Data, "offer-1");
            await _service.PublisherSendOfferAsync(healthySession.Data, "offer-2");

            healthyViewerMock.Verify(v => v.ReceiveOfferAsync(healthySession.Data, "offer-2"), Times.Once);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId), "Only the healthy session should remain.");
        }

        // The publisher page (video-stream.js) doesn't finish starting a session until the server has
        // taken its offer, so whatever the offer waits for, the start waits for.
        private Mock<IVideoPublisherHandle> CreatePublisherThatSendsOffers(Guid clientId)
        {
            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            publisherMock
                .Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns((Guid sessionId, string _, bool _, int _, int _) => _service.PublisherSendOfferAsync(sessionId, "offer"));
            return publisherMock;
        }

        private (Mock<IVideoPublisherHandle> Publisher, TaskCompletionSource Hangs) CreatePublisherThatHangs(Guid clientId, bool sendsOffer = false)
        {
            TaskCompletionSource hangs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IVideoPublisherHandle> mock = CreatePublisherMock(clientId);
            mock.Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(async (Guid sessionId, string _, bool _, int _, int _) =>
                {
                    if (sendsOffer)
                    {
                        await _service.PublisherSendOfferAsync(sessionId, "offer");
                    }

                    await hangs.Task;
                });
            return (mock, hangs);
        }

        // A kiosk page whose app was restarted: calls into it hang until Blazor gives up on them.
        [TestMethod]
        public async Task ViewerThatNeverAnswers_OnlyEndsItsOwnSession()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherThatSendsOffers(clientId);
            RegisterPublisherWithToken(publisherMock.Object);

            TaskCompletionSource answer = new();
            Guid deadSessionId = Guid.Empty;
            Mock<IVideoViewerHandle> deadViewerMock = new();
            deadViewerMock.Setup(v => v.ReceiveOfferAsync(It.IsAny<Guid>(), It.IsAny<string>()))
                .Callback((Guid sessionId, string _) => deadSessionId = sessionId)
                .Returns(answer.Task);
            Mock<IVideoViewerHandle> liveViewerMock = new();

            Result<Guid> live = await CreateSessionAsync(clientId, viewingClientId, liveViewerMock.Object);
            Task<Result<Guid>> deadStart = CreateSessionAsync(clientId, viewingClientId, deadViewerMock.Object);

            Assert.AreSame(deadStart, await Task.WhenAny(deadStart, Task.Delay(TimeSpan.FromSeconds(5))), "The start waited for a viewer that never answers.");

            // Blazor gives up on the call after a minute.
            answer.SetException(new TaskCanceledException());
            for (int i = 0; i < 100 && _service.GetActiveSessionCount(clientId) > 1; i++)
            {
                await Task.Delay(20);
            }

            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId), "Only the live viewer's session should be left.");
            publisherMock.Verify(p => p.EndSessionAsync(deadSessionId), Times.Once, "The camera should stop sending to the dead viewer.");
            publisherMock.Verify(p => p.EndSessionAsync(live.Data), Times.Never);
            liveViewerMock.Verify(v => v.SessionEndedAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);

            // Still registered: the next viewer uses it, and the kiosk is never told to start another.
            Assert.IsTrue((await CreateSessionAsync(clientId, viewingClientId, new Mock<IVideoViewerHandle>().Object)).IsSuccess);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task ViewerWhoseAnswerFails_IsToldSoItCanTryAgain()
        {
            Guid clientId = Guid.NewGuid();
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);

            Mock<IVideoViewerHandle> viewerMock = new();
            viewerMock.Setup(v => v.ReceiveOfferAsync(It.IsAny<Guid>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("Bad offer"));

            Result<Guid> session = await CreateSessionAsync(clientId, Guid.NewGuid(), viewerMock.Object);
            await _service.PublisherSendOfferAsync(session.Data, "offer");

            viewerMock.Verify(v => v.SessionEndedAsync(session.Data, It.IsAny<string?>()), Times.Once);
        }

        // Sent milliseconds apart, so when a browser goes they time out together, in either order.
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task OfferAndCandidateBothFail_ViewerIsToldOnce(bool candidateFirst)
        {
            Guid clientId = Guid.NewGuid();
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);

            TaskCompletionSource offer = new();
            TaskCompletionSource candidate = new();
            Mock<IVideoViewerHandle> viewerMock = new();
            viewerMock.Setup(v => v.ReceiveOfferAsync(It.IsAny<Guid>(), It.IsAny<string>())).Returns(offer.Task);
            viewerMock.Setup(v => v.ReceiveIceCandidateAsync(It.IsAny<Guid>(), It.IsAny<string>())).Returns(candidate.Task);

            Result<Guid> session = await CreateSessionAsync(clientId, Guid.NewGuid(), viewerMock.Object);
            await _service.PublisherSendOfferAsync(session.Data, "offer");
            Task sendingCandidate = _service.PublisherSendIceCandidateAsync(session.Data, "candidate");

            (candidateFirst ? candidate : offer).SetException(new TaskCanceledException());
            (candidateFirst ? offer : candidate).SetException(new TaskCanceledException());
            await sendingCandidate.WaitAsync(TimeSpan.FromSeconds(5));

            viewerMock.Verify(v => v.SessionEndedAsync(session.Data, It.IsAny<string?>()), Times.Once);
        }

        [TestMethod]
        public async Task PublisherReportSessionErrorAsync_DoesNotWaitForAViewerThatNeverAnswers()
        {
            Guid clientId = Guid.NewGuid();
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);

            Mock<IVideoViewerHandle> viewerMock = new();
            viewerMock.Setup(v => v.SessionEndedAsync(It.IsAny<Guid>(), It.IsAny<string?>())).Returns(new TaskCompletionSource().Task);

            Result<Guid> session = await CreateSessionAsync(clientId, Guid.NewGuid(), viewerMock.Object);
            Task report = _service.PublisherReportSessionErrorAsync(session.Data, "The WebRTC connection failed.");

            Assert.AreSame(report, await Task.WhenAny(report, Task.Delay(TimeSpan.FromSeconds(5))));
        }

        [TestMethod]
        public async Task DeadPublisher_IsDroppedAndTheNextViewerStartsANewOne()
        {
            Guid clientId = Guid.NewGuid();
            Guid viewingClientId = Guid.NewGuid();

            // It worked once, then its page went: Blazor cancels each call after a minute.
            Mock<IVideoPublisherHandle> deadMock = CreatePublisherMock(clientId);
            deadMock.SetupSequence(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(Task.CompletedTask)
                .ThrowsAsync(new TaskCanceledException())
                .ThrowsAsync(new TaskCanceledException());
            RegisterPublisherWithToken(deadMock.Object);

            Mock<IVideoPublisherHandle> newMock = CreatePublisherThatSendsOffers(clientId);
            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => _service.RegisterPublisher(newMock.Object, token))
                .ReturnsAsync(Result<bool>.Ok(true));

            Mock<IVideoViewerHandle> firstViewerMock = new();
            Mock<IVideoViewerHandle> secondViewerMock = new();
            Result<Guid> first = await CreateSessionAsync(clientId, viewingClientId, firstViewerMock.Object);

            // Once can be a page that was only away for a moment.
            Assert.IsFalse((await CreateSessionAsync(clientId, viewingClientId, secondViewerMock.Object)).IsSuccess);
            firstViewerMock.Verify(v => v.SessionEndedAsync(first.Data, It.IsAny<string?>()), Times.Never);

            _time.Pass(TimeSpan.FromMinutes(1));
            Assert.IsFalse((await CreateSessionAsync(clientId, viewingClientId, secondViewerMock.Object)).IsSuccess);
            firstViewerMock.Verify(v => v.SessionEndedAsync(first.Data, "Video source disconnected."), Times.Once);

            Result<Guid> retry = await CreateSessionAsync(clientId, viewingClientId, secondViewerMock.Object);

            Assert.IsTrue(retry.IsSuccess, retry.Error);
            secondViewerMock.Verify(v => v.ReceiveOfferAsync(retry.Data, "offer"), Times.Once);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()), Times.Once);
        }

        // A camera's kiosk loses power and comes back: calls to its old page hang for a minute.
        [TestMethod]
        public async Task NewCameraPage_TakesOverAStartStuckOnTheOldOne()
        {
            Guid clientId = Guid.NewGuid();
            (Mock<IVideoPublisherHandle> deadMock, TaskCompletionSource hangs) = CreatePublisherThatHangs(clientId);
            RegisterPublisherWithToken(deadMock.Object);
            Mock<IVideoViewerHandle> viewerMock = new();
            Task<Result<Guid>> asked = CreateSessionAsync(clientId, Guid.NewGuid(), viewerMock.Object);

            RegisterPublisherWithToken(CreatePublisherThatSendsOffers(clientId).Object);
            Result<Guid> result = await asked.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsTrue(result.IsSuccess, result.Error);
            viewerMock.Verify(v => v.ReceiveOfferAsync(result.Data, "offer"), Times.Once);

            // The old page's minute ends, which mustn't disturb the new one.
            hangs.SetException(new TaskCanceledException());
            await Task.Delay(100);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
            viewerMock.Verify(v => v.SessionEndedAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
            Assert.IsTrue((await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>())).IsSuccess);
        }

        // The kiosk is back, but nobody has opened its camera page again. Only the server can ask it to.
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task CameraPageWhoseBrowserHasGone_IsReplacedWithoutWaitingForIt(bool goesWhileStarting)
        {
            Guid clientId = Guid.NewGuid();
            (Mock<IVideoPublisherHandle> deadMock, _) = CreatePublisherThatHangs(clientId);
            deadMock.Setup(p => p.HasGone).Returns(!goesWhileStarting);
            RegisterPublisherWithToken(deadMock.Object);
            Mock<IVideoPublisherHandle> newMock = CreatePublisherThatSendsOffers(clientId);
            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => _service.RegisterPublisher(newMock.Object, token))
                .ReturnsAsync(Result<bool>.Ok(true));

            Task<Result<Guid>> asked = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            deadMock.Setup(p => p.HasGone).Returns(true);
            Result<Guid> result = await asked.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsTrue(result.IsSuccess, result.Error);
            newMock.Verify(p => p.StartSessionAsync(result.Data, "Webcam 1", false, 1920, 1080), Times.Once);
            deadMock.Verify(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()), Times.Exactly(goesWhileStarting ? 1 : 0));
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()), Times.Once);
        }

        [TestMethod]
        public async Task ViewerThatLeft_DoesNotHaveTheKioskOpenItsCameraAgain()
        {
            Guid clientId = Guid.NewGuid();
            (Mock<IVideoPublisherHandle> deadMock, _) = CreatePublisherThatHangs(clientId);
            RegisterPublisherWithToken(deadMock.Object);
            using CancellationTokenSource left = new();
            Task<Result<Guid>> asked = _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, Mock.Of<IVideoViewerHandle>(), left.Token);

            await left.CancelAsync();
            deadMock.Setup(p => p.HasGone).Returns(true);

            Assert.IsFalse((await asked.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task OldCameraPage_ThrownAwayAfterBeingReplaced_IsNotALostCamera()
        {
            Guid clientId = Guid.NewGuid();
            Mock<IVideoPublisherHandle> oldMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(oldMock.Object);
            Mock<IVideoViewerHandle> viewerMock = new();
            Result<Guid> old = await CreateSessionAsync(clientId, Guid.NewGuid(), viewerMock.Object);
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);
            await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            _service.UnregisterPublisher(oldMock.Object);

            _events.Verify(x => x.CameraLost(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
            viewerMock.Verify(v => v.SessionEndedAsync(old.Data, "Video source disconnected."), Times.Once);
        }

        // The page drops off long enough for its start call to be lost, then the same page comes back.
        [TestMethod]
        public async Task CameraPageThatComesBack_KeepsItsViewers_WhenTheLostStartFails()
        {
            Guid clientId = Guid.NewGuid();
            Mock<IVideoPublisherHandle> pageMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(pageMock.Object);
            _clientServiceMock.Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>())).ReturnsAsync(Result<bool>.Fail("Offline"));
            Mock<IVideoViewerHandle> watchingMock = new();
            Result<Guid> watching = await CreateSessionAsync(clientId, Guid.NewGuid(), watchingMock.Object);
            TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid lostSessionId = Guid.Empty;
            pageMock.Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Callback((Guid sessionId, string _, bool _, int _, int _) => lostSessionId = sessionId)
                .Returns(lost.Task);

            Task<Result<Guid>> asked = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            pageMock.Setup(p => p.HasGone).Returns(true);
            Assert.IsFalse((await asked.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            pageMock.Setup(p => p.HasGone).Returns(false);
            lost.SetException(new TaskCanceledException());
            await Task.Delay(100);

            watchingMock.Verify(v => v.SessionEndedAsync(watching.Data, It.IsAny<string?>()), Times.Never);
            _events.Verify(x => x.CameraLost(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));

            // Only the answer may have been lost, with the camera open for nobody.
            pageMock.Verify(p => p.EndSessionAsync(lostSessionId), Times.Once);

            pageMock.Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>())).Returns(Task.CompletedTask);
            Assert.IsTrue((await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>())).IsSuccess);
        }

        // Away for too short a time to count as gone, so nothing notices until the call gives up.
        [TestMethod]
        public async Task CameraPageAwayForAMoment_KeepsItsViewers_HoweverManyStartsWereLost()
        {
            Guid clientId = Guid.NewGuid();
            Mock<IVideoPublisherHandle> pageMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(pageMock.Object);
            Mock<IVideoViewerHandle> watchingMock = new();
            Result<Guid> watching = await CreateSessionAsync(clientId, Guid.NewGuid(), watchingMock.Object);
            TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<Guid> lostSessions = [];
            pageMock.Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Callback((Guid sessionId, string _, bool _, int _, int _) => lostSessions.Add(sessionId))
                .Returns(lost.Task);

            Task<Result<Guid>> one = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            Task<Result<Guid>> two = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            lost.SetException(new TaskCanceledException());

            Assert.IsFalse((await one.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.IsFalse((await two.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            watchingMock.Verify(v => v.SessionEndedAsync(watching.Data, It.IsAny<string?>()), Times.Never);
            _events.Verify(x => x.CameraLost(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));

            // Only the answers may have been lost, with the camera open for nobody.
            Assert.HasCount(2, lostSessions);
            lostSessions.ForEach(x => pageMock.Verify(p => p.EndSessionAsync(x), Times.Once));

            // One that works in between makes the next lost one a first again.
            pageMock.SetupSequence(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(Task.CompletedTask)
                .ThrowsAsync(new TaskCanceledException());
            Assert.IsTrue((await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>())).IsSuccess);
            Assert.IsFalse((await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>())).IsSuccess);
            watchingMock.Verify(v => v.SessionEndedAsync(watching.Data, It.IsAny<string?>()), Times.Never);
        }

        // Each call takes a minute to fail, and a viewer asks again after 45 seconds, before it has.
        [TestMethod]
        public async Task StuckCameraPage_IsReplaced_WhenAStartAskedForLaterIsLostToo()
        {
            Guid clientId = Guid.NewGuid();
            (_, List<TaskCompletionSource> starts) = PageThatAnswersWhenTold(clientId);
            Task<Result<Guid>> first = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(45));
            Task<Result<Guid>> second = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            starts[0].SetException(new TaskCanceledException());
            Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()), Times.Never);
            starts[1].SetException(new TaskCanceledException());
            Assert.IsFalse((await second.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);

            await AssertNextViewerStartsANewPageAsync(clientId);
        }

        // When a network just goes quiet the server takes up to 30 seconds to notice, so nothing says the page went.
        [TestMethod]
        public async Task CameraPageOutOfTouch_IsKept_WhenEveryStartFromThatTimeIsLost()
        {
            Guid clientId = Guid.NewGuid();
            (_, List<TaskCompletionSource> starts) = PageThatAnswersWhenTold(clientId);
            Mock<IVideoViewerHandle> watchingMock = new();
            Task<Result<Guid>> works = CreateSessionAsync(clientId, Guid.NewGuid(), watchingMock.Object);
            starts[0].SetResult();
            Result<Guid> watching = await works.WaitAsync(TimeSpan.FromSeconds(5));
            _time.Pass(TimeSpan.FromSeconds(60));
            Task<Result<Guid>> one = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(25));
            Task<Result<Guid>> two = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            starts[1].SetException(new TaskCanceledException());
            Assert.IsFalse((await one.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            starts[2].SetException(new TaskCanceledException());
            Assert.IsFalse((await two.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);

            watchingMock.Verify(v => v.SessionEndedAsync(watching.Data, It.IsAny<string?>()), Times.Never);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
        }

        // Two moments away, with a picture started in between: the page isn't stuck.
        [TestMethod]
        public async Task CameraPageThatAnsweredSince_IsKept_WhenOlderStartsTurnOutLost()
        {
            Guid clientId = Guid.NewGuid();
            (_, List<TaskCompletionSource> starts) = PageThatAnswersWhenTold(clientId);
            Mock<IVideoViewerHandle> watchingMock = new();
            Task<Result<Guid>> before = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(20));
            Task<Result<Guid>> works = CreateSessionAsync(clientId, Guid.NewGuid(), watchingMock.Object);
            starts[1].SetResult();
            Result<Guid> watching = await works.WaitAsync(TimeSpan.FromSeconds(5));
            _time.Pass(TimeSpan.FromSeconds(60));
            Task<Result<Guid>> after = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            starts[0].SetException(new TaskCanceledException());
            Assert.IsFalse((await before.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            starts[2].SetException(new TaskCanceledException());
            Assert.IsFalse((await after.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);

            Assert.IsTrue(watching.IsSuccess, watching.Error);
            watchingMock.Verify(v => v.SessionEndedAsync(watching.Data, It.IsAny<string?>()), Times.Never);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
        }

        // Its screen gives up after 30 seconds, and the camera has to open in that time too.
        [TestMethod]
        public async Task ViewerWhoJoinedAWait_WaitsNoLongerThanAnyOther()
        {
            Guid clientId = Guid.NewGuid();
            List<string> commands = KioskThatIsSlow(clientId);
            Task<Result<Guid>> first = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(10));
            Task<Result<Guid>> second = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            _time.Pass(TimeSpan.FromSeconds(5));
            Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.HasCount(1, commands);
            Assert.IsFalse(second.IsCompleted);

            _time.Pass(TimeSpan.FromSeconds(10));
            Assert.IsFalse((await second.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        }

        private (Mock<IVideoPublisherHandle> Page, List<TaskCompletionSource> Starts) PageThatAnswersWhenTold(Guid clientId)
        {
            List<TaskCompletionSource> starts = [];
            Mock<IVideoPublisherHandle> pageMock = CreatePublisherMock(clientId);
            pageMock.Setup(p => p.StartSessionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
                .Returns(() =>
                {
                    starts.Add(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    return starts[^1].Task;
                });
            RegisterPublisherWithToken(pageMock.Object);
            return (pageMock, starts);
        }

        private async Task AssertNextViewerStartsANewPageAsync(Guid clientId)
        {
            Mock<IVideoPublisherHandle> newMock = CreatePublisherMock(clientId);
            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => _service.RegisterPublisher(newMock.Object, token))
                .ReturnsAsync(Result<bool>.Ok(true));

            Result<Guid> next = await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(next.IsSuccess, next.Error);
            newMock.Verify(p => p.StartSessionAsync(next.Data, "Webcam 1", false, 1920, 1080), Times.Once);
        }

        private static async Task UntilAsync(Func<bool> happened)
        {
            for (int i = 0; i < 100 && !happened(); i++)
            {
                await Task.Delay(20);
            }

            Assert.IsTrue(happened());
        }

        // Each command to a kiosk opens its camera page again, in place of the one before.
        [TestMethod]
        public async Task ViewersWaitingForTheSameCameraPage_AskTheKioskOnce()
        {
            Guid clientId = Guid.NewGuid();
            List<string> commands = KioskThatIsSlow(clientId);
            using CancellationTokenSource leaves = new();
            Task<Result<Guid>> first = _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, Mock.Of<IVideoViewerHandle>(), leaves.Token);
            Task<Result<Guid>> second = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            Assert.HasCount(1, commands);

            // The one that asked first leaving doesn't take the page from the other.
            await leaves.CancelAsync();
            Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.IsTrue(_service.RegisterPublisher(CreatePublisherMock(clientId).Object, commands[0]));

            Result<Guid> result = await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(result.IsSuccess, result.Error);
        }

        // The kiosk is slow, and a second command would close the page it's opening.
        [TestMethod]
        public async Task ViewerWhoJoinedAWaitThatRanOut_GetsThePageItWasFor()
        {
            Guid clientId = Guid.NewGuid();
            List<string> commands = KioskThatIsSlow(clientId);
            Task<Result<Guid>> first = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(3));
            Task<Result<Guid>> second = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            _time.Pass(TimeSpan.FromSeconds(12));
            Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            await Task.Delay(50);
            Assert.HasCount(1, commands);

            Assert.IsTrue(_service.RegisterPublisher(CreatePublisherMock(clientId).Object, commands[0]));
            Result<Guid> result = await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(result.IsSuccess, result.Error);
        }

        // The command may have been lost, so the next to ask sends another.
        [TestMethod]
        public async Task CameraPageThatNeverCame_IsAskedForAgainByTheNextViewer()
        {
            Guid clientId = Guid.NewGuid();
            List<string> commands = KioskThatIsSlow(clientId);
            Task<Result<Guid>> first = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            _time.Pass(TimeSpan.FromSeconds(15));
            Assert.IsFalse((await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);

            Task<Result<Guid>> next = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            await UntilAsync(() => commands.Count == 2);
            Assert.IsTrue(_service.RegisterPublisher(CreatePublisherMock(clientId).Object, commands[1]));
            Assert.IsTrue((await next.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        }

        // The old page goes at the very moment the new one arrives.
        [TestMethod]
        public async Task NewCameraPage_ArrivingWhileTheOldOneIsRemoved_IsKept()
        {
            Guid clientId = Guid.NewGuid();
            Mock<IVideoPublisherHandle> oldMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(oldMock.Object);
            Mock<IVideoPublisherHandle> newMock = CreatePublisherMock(clientId);
            int reads = 0;
            oldMock.SetupGet(p => p.ClientId).Returns(() =>
            {
                if (++reads == 2)
                {
                    RegisterPublisherWithToken(newMock.Object);
                }

                return clientId;
            });

            _service.UnregisterPublisher(oldMock.Object);

            Result<Guid> result = await CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            Assert.IsTrue(result.IsSuccess, result.Error);
            newMock.Verify(p => p.StartSessionAsync(result.Data, "Webcam 1", false, 1920, 1080), Times.Once);
        }

        // Takes the command and opens nothing until the test does. Returns the token each command carried.
        private List<string> KioskThatIsSlow(Guid clientId)
        {
            List<string> commands = [];
            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => commands.Add(token))
                .ReturnsAsync(Result<bool>.Ok(true));
            return commands;
        }

        // Stands still until the test moves it on.
        private sealed class HeldTime : TimeProvider
        {
            private readonly List<Wait> _waits = [];
            private long _now;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => Interlocked.Read(ref _now);

            public void Pass(TimeSpan time)
            {
                Wait[] over;

                lock (_waits)
                {
                    long now = Interlocked.Add(ref _now, time.Ticks);
                    over = [.. _waits.Where(x => x.Until <= now)];
                    _waits.RemoveAll(x => x.Until <= now);
                }

                foreach (Wait wait in over)
                {
                    wait.End();
                }
            }

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                Wait wait = new(_waits, () => callback(state));

                lock (_waits)
                {
                    wait.Until = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : GetTimestamp() + dueTime.Ticks;
                    _waits.Add(wait);
                }

                return wait;
            }

            private sealed class Wait(List<Wait> waits, Action end) : ITimer
            {
                public long Until { get; set; }

                public Action End { get; } = end;

                public bool Change(TimeSpan dueTime, TimeSpan period) => true;

                public void Dispose()
                {
                    lock (waits)
                    {
                        waits.Remove(this);
                    }
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();
                    return ValueTask.CompletedTask;
                }
            }
        }

        // Its viewer has a connection to the old page by now, and has to close that before the next.
        [TestMethod]
        public async Task NewCameraPage_AfterTheOldOneSentItsOffer_FailsTheStartStraightAway()
        {
            Guid clientId = Guid.NewGuid();
            (Mock<IVideoPublisherHandle> deadMock, _) = CreatePublisherThatHangs(clientId, sendsOffer: true);
            RegisterPublisherWithToken(deadMock.Object);
            Task<Result<Guid>> asked = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());

            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);

            Assert.IsFalse((await asked.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
            Assert.AreEqual(0, _service.GetActiveSessionCount(clientId));
        }

        // Slow rather than dead: it opened the camera after all, so it's told to let go of it.
        [TestMethod]
        public async Task OldCameraPage_ThatStartsAfterBeingReplaced_LetsGoOfTheCamera()
        {
            Guid clientId = Guid.NewGuid();
            (Mock<IVideoPublisherHandle> slowMock, TaskCompletionSource opens) = CreatePublisherThatHangs(clientId);
            RegisterPublisherWithToken(slowMock.Object);
            Task<Result<Guid>> asked = CreateSessionAsync(clientId, Guid.NewGuid(), Mock.Of<IVideoViewerHandle>());
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);
            Result<Guid> result = await asked.WaitAsync(TimeSpan.FromSeconds(5));

            opens.SetResult();
            await Task.Delay(100);

            slowMock.Verify(p => p.EndSessionAsync(It.Is<Guid>(id => id != result.Data)), Times.Once);
        }

        [TestMethod]
        public async Task CreateStaffSessionAsync_WithRegisteredPublisher_StartsSessionWithoutToken()
        {
            Guid clientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(publisherMock.Object);

            Result<Guid> result = await _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, new Mock<IVideoViewerHandle>().Object, CancellationToken.None);

            Assert.IsTrue(result.Success, result.Error);
            publisherMock.Verify(p => p.StartSessionAsync(result.Data, "Webcam 1", false, 1280, 720), Times.Once);
            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
        }

        [TestMethod]
        public async Task CreateStaffSessionAsync_NoPublisherYet_LaunchesPublisherOnClient()
        {
            Guid clientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);

            _clientServiceMock
                .Setup(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()))
                .Callback<Guid, string>((_, token) => _service.RegisterPublisher(publisherMock.Object, token))
                .ReturnsAsync(Result<bool>.Ok(true));

            Result<Guid> result = await _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, new Mock<IVideoViewerHandle>().Object, CancellationToken.None);

            Assert.IsTrue(result.Success, result.Error);
            _clientServiceMock.Verify(c => c.StartVideoPublisherOnClientAsync(clientId, It.IsAny<string>()), Times.Once);
        }

        [TestMethod]
        public async Task PublisherReportFirstFrame_TellsOnlyThatSessionsViewer()
        {
            Guid clientId = Guid.NewGuid();
            RegisterPublisherWithToken(CreatePublisherMock(clientId).Object);
            Mock<IVideoViewerHandle> kioskViewer = new();
            Mock<IVideoViewerHandle> staffViewer = new();
            staffViewer.Setup(v => v.FirstFrameAsync(It.IsAny<Guid>(), It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("Its page has gone"));
            await CreateSessionAsync(clientId, Guid.NewGuid(), kioskViewer.Object);
            Result<Guid> staff = await _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, staffViewer.Object, CancellationToken.None);

            _service.PublisherReportFirstFrame(staff.Data, "first frame 1920x1080");
            _service.PublisherReportFirstFrame(Guid.NewGuid(), "first frame 1920x1080");

            staffViewer.Verify(v => v.FirstFrameAsync(staff.Data, "first frame 1920x1080"), Times.Once);
            kioskViewer.Verify(v => v.FirstFrameAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task StaffAndKioskSessions_OnSameSource_AreRoutedSeparately_AndEndIndependently()
        {
            Guid clientId = Guid.NewGuid();
            Guid kioskClientId = Guid.NewGuid();

            Mock<IVideoPublisherHandle> publisherMock = CreatePublisherMock(clientId);
            RegisterPublisherWithToken(publisherMock.Object);

            Mock<IVideoViewerHandle> kioskViewerMock = new();
            Mock<IVideoViewerHandle> staffViewerMock = new();

            Result<Guid> kioskSession = await CreateSessionAsync(clientId, kioskClientId, kioskViewerMock.Object);
            Result<Guid> staffSession = await _service.CreateStaffSessionAsync(clientId, "Webcam 1", false, 1280, 720, staffViewerMock.Object, CancellationToken.None);

            Assert.IsTrue(kioskSession.Success, kioskSession.Error);
            Assert.IsTrue(staffSession.Success, staffSession.Error);
            Assert.AreEqual(2, _service.GetActiveSessionCount(clientId));

            await _service.PublisherSendOfferAsync(staffSession.Data, "staff-offer");
            staffViewerMock.Verify(v => v.ReceiveOfferAsync(staffSession.Data, "staff-offer"), Times.Once);
            kioskViewerMock.Verify(v => v.ReceiveOfferAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);

            // Closing the staff preview must leave the kiosk's picture running.
            await _service.EndSessionAsync(staffSession.Data);

            Assert.AreEqual(1, _service.GetActiveSessionCount(clientId));
            publisherMock.Verify(p => p.EndSessionAsync(staffSession.Data), Times.Once);
            publisherMock.Verify(p => p.EndSessionAsync(kioskSession.Data), Times.Never);
            kioskViewerMock.Verify(v => v.SessionEndedAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        }
    }
}
