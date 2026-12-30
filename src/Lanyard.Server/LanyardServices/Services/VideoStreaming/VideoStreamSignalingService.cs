using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DTO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Lanyard.Application.Services.VideoStreaming;

public class VideoStreamSignalingService(IServiceScopeFactory scopeFactory, IVideoStreamTokenService tokenService, IKioskEventLog kioskEvents, ILogger<VideoStreamSignalingService> logger, TimeProvider time) : IVideoStreamSignalingService
{
    private static readonly TimeSpan PublisherStartTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan GoneCheckInterval = TimeSpan.FromSeconds(1);

    // Starts lost within this of each other can be one moment away: any longer and HasGone says so.
    private static readonly TimeSpan OneMomentAway = TimeSpan.FromSeconds(10);

    // The browser's own words for a camera that won't open, from a publisher page still running
    // a cached copy of liveCapture.js from before it explained the error itself.
    private const string RawCameraStartError = "Could not start video source";
    private const string CameraStartError = "The kiosk couldn't start the camera. If it's a capture card, check the device plugged into it is switched on and sending a picture.";

    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly IVideoStreamTokenService _tokenService = tokenService;
    private readonly ILogger<VideoStreamSignalingService> _logger = logger;

    private readonly ConcurrentDictionary<Guid, IVideoPublisherHandle> _publishers = new();
    private readonly ConcurrentDictionary<Guid, PublisherLaunch> _launches = new();

    private readonly ConditionalWeakTable<IVideoPublisherHandle, StartHistory> _starts = new();

    private readonly ConcurrentDictionary<Guid, SessionState> _sessions = new();

    // One command to a kiosk to open its camera page, shared by every viewer waiting for that page:
    // a second command would open it again, in place of the first.
    private sealed class PublisherLaunch
    {
        public TaskCompletionSource<IVideoPublisherHandle> Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(IVideoPublisherHandle? Publisher, bool TimedOut)> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Tells a page that's stuck from one that was away for a moment. A lost start takes a minute to
    // fail, so what matters is when each was asked for.
    private sealed class StartHistory
    {
        private readonly Lock _lock = new();
        private long? _answered;
        private long? _firstLost;

        public void Answered(long now)
        {
            lock (_lock)
            {
                _answered = now;
                _firstLost = null;
            }
        }

        // True when one asked for well before this was lost too, with nothing answered since.
        public bool Lost(long asked, TimeProvider time)
        {
            lock (_lock)
            {
                if (_answered > asked)
                {
                    return false;
                }

                if (_firstLost is not long first)
                {
                    _firstLost = asked;
                    return false;
                }

                _firstLost = Math.Min(first, asked);
                return time.GetElapsedTime(_firstLost.Value, Math.Max(first, asked)) >= OneMomentAway;
            }
        }
    }

    private sealed class SessionState
    {
        public required Guid SessionId { get; init; }
        public required Guid SourceClientId { get; init; }
        public required string DeviceName { get; init; }
        public required IVideoViewerHandle Viewer { get; init; }
        public required IVideoPublisherHandle Publisher { get; init; }

        // Set when the publisher reports the session failed. It can report that before
        // StartSessionAsync returns (e.g. the camera won't open), when the viewer doesn't know
        // the session id yet and would drop the news, so CreateSession returns it as the error.
        public string? FailedWith { get; set; }

        // Set once the publisher has offered its picture, when the viewer opens a connection to it.
        public bool Offered { get; set; }

        // Completes when another publisher takes over from this one.
        public TaskCompletionSource PublisherReplaced { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool RegisterPublisher(IVideoPublisherHandle publisher, string? publisherToken)
    {
        // Only a page launched off a server StartVideoPublisher command holds a valid token,
        // so an attacker opening /video-publisher/{clientId} directly cannot seize the source.
        if (!_tokenService.ValidatePublisherToken(publisher.ClientId, publisherToken))
        {
            _logger.LogWarning("Rejected video publisher registration for client {ClientId}: invalid or missing token.", publisher.ClientId);
            return false;
        }

        _publishers[publisher.ClientId] = publisher;

        _logger.LogInformation("Video publisher registered for client {ClientId}", publisher.ClientId);

        if (_launches.TryRemove(publisher.ClientId, out PublisherLaunch? launch))
        {
            launch.Registered.TrySetResult(publisher);
        }

        foreach (SessionState session in _sessions.Values.Where(x => x.SourceClientId == publisher.ClientId && !ReferenceEquals(x.Publisher, publisher)))
        {
            session.PublisherReplaced.TrySetResult();
        }

        return true;
    }

    public void UnregisterPublisher(IVideoPublisherHandle publisher)
    {
        // Only deregister if this exact instance is still current; a relaunched publisher
        // page must not be evicted by the old circuit's dispose. In one step, as it can be
        // registering right now.
        bool wasCurrent = _publishers.TryRemove(KeyValuePair.Create(publisher.ClientId, publisher));

        _logger.LogInformation("Video publisher unregistered for client {ClientId}", publisher.ClientId);

        foreach (SessionState session in _sessions.Values.Where(x => ReferenceEquals(x.Publisher, publisher)).ToList())
        {
            if (_sessions.TryRemove(session.SessionId, out _))
            {
                session.FailedWith = "Video source disconnected.";

                // An old page can be thrown away minutes after a new one took over, with the camera working.
                if (wasCurrent)
                {
                    kioskEvents.CameraLost(session.SourceClientId, session.DeviceName);
                }

                _ = NotifyViewerSessionEndedAsync(session, "Video source disconnected.");
            }
        }
    }

    public async Task<Result<Guid>> CreateSessionAsync(Guid sourceClientId, Guid viewingClientId, string? viewerToken,
        string deviceName, bool enableAudio, int idealWidth, int idealHeight, IVideoViewerHandle viewer,
        CancellationToken cancellationToken)
    {
        try
        {
            // The viewer token proves this request came from a kiosk a client actually launched,
            // not from someone who simply opened the (unguessable) kiosk URL in a browser.
            if (!_tokenService.ValidateViewerToken(viewingClientId, viewerToken))
            {
                _logger.LogWarning("Rejected video session request from client {ViewingClientId}: invalid or missing viewer token.", viewingClientId);
                return Result<Guid>.Fail("This kiosk is not authorised to open a video stream.");
            }

            return await CreateSessionCoreAsync(sourceClientId, deviceName, enableAudio, idealWidth, idealHeight, viewer, "kiosk", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating video session for client {ClientId}", sourceClientId);
            return Result<Guid>.Fail(ex.Message);
        }
    }

    public Task<Result<Guid>> CreateStaffSessionAsync(Guid sourceClientId, string deviceName, bool enableAudio,
        int idealWidth, int idealHeight, IVideoViewerHandle viewer, CancellationToken cancellationToken)
    {
        return CreateSessionCoreAsync(sourceClientId, deviceName, enableAudio, idealWidth, idealHeight, viewer, "staff preview", cancellationToken);
    }

    private async Task<Result<Guid>> CreateSessionCoreAsync(Guid sourceClientId, string deviceName, bool enableAudio,
        int idealWidth, int idealHeight, IVideoViewerHandle viewer, string viewerKind, CancellationToken cancellationToken)
    {
        try
        {
            if (!_publishers.TryGetValue(sourceClientId, out IVideoPublisherHandle? publisher) || publisher.HasGone)
            {
                publisher = await WaitForPublisherAsync(sourceClientId, cancellationToken);
            }

            if (publisher == null)
            {
                return Result<Guid>.Fail("Video publisher did not start on the source client.");
            }

            Guid sessionId = Guid.NewGuid();

            SessionState session = new()
            {
                SessionId = sessionId,
                SourceClientId = sourceClientId,
                DeviceName = deviceName,
                Viewer = viewer,
                Publisher = publisher
            };

            _sessions[sessionId] = session;
            long asked = time.GetTimestamp();

            // One that registered just now couldn't see this session to tell it.
            if (_publishers.TryGetValue(sourceClientId, out IVideoPublisherHandle? latest) && !ReferenceEquals(latest, publisher))
            {
                session.PublisherReplaced.TrySetResult();
            }

            try
            {
                Task starting = publisher.StartSessionAsync(sessionId, deviceName, enableAudio, idealWidth, idealHeight);

                while (!starting.IsCompleted && !session.PublisherReplaced.Task.IsCompleted && !publisher.HasGone)
                {
                    await Task.WhenAny(starting, session.PublisherReplaced.Task, Task.Delay(GoneCheckInterval, CancellationToken.None));
                }

                // A page that has gone takes a minute to fail, and its kiosk can be back well before that.
                if (!starting.IsCompleted)
                {
                    _sessions.TryRemove(sessionId, out _);
                    _ = AbandonStartAsync(session, starting);

                    // Nobody is waiting for it any more, so don't have the kiosk open its camera again.
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return Result<Guid>.Fail("The video session request was cancelled.");
                    }

                    // With an offer, the viewer has a connection to the old page to close before it asks again.
                    return session.Offered
                        ? Result<Guid>.Fail("The video publisher is no longer reachable.")
                        : await CreateSessionCoreAsync(sourceClientId, deviceName, enableAudio, idealWidth, idealHeight, viewer, viewerKind, cancellationToken);
                }

                await starting;
                _starts.GetOrCreateValue(publisher).Answered(time.GetTimestamp());
            }
            // It can have been away too briefly to count as gone, with others still watching.
            catch (OperationCanceledException ex) when (!publisher.HasGone && IsCurrent(publisher) && !_starts.GetOrCreateValue(publisher).Lost(asked, time))
            {
                _sessions.TryRemove(sessionId, out _);
                _logger.LogWarning(ex, "Video publisher for client {ClientId} didn't answer the start of session {SessionId}; kept in case it was only away for a moment.", sourceClientId, sessionId);

                // Not awaited: a stuck page would take another minute.
                _ = LetGoOfCameraAsync(session);

                return Result<Guid>.Fail("The video publisher is no longer reachable.");
            }
            catch (Exception ex)
            {
                _sessions.TryRemove(sessionId, out _);
                UnregisterPublisher(publisher);

                _logger.LogWarning(ex, "Video publisher for client {ClientId} failed to start a session; deregistered.", sourceClientId);

                return Result<Guid>.Fail("The video publisher is no longer reachable.");
            }

            // The session ended while it was starting (the camera wouldn't open, or the publisher
            // went away). The viewer doesn't know the session id yet, so it would miss the
            // SessionEnded notice and wait for an offer that never comes: fail here instead.
            if (!_sessions.ContainsKey(sessionId))
            {
                return Result<Guid>.Fail(session.FailedWith ?? "The video source stopped before the picture started.");
            }

            kioskEvents.CameraBack(sourceClientId, deviceName);

            _logger.LogInformation("Video session {SessionId} created ({ViewerKind}): client {ClientId} device '{DeviceName}'", sessionId, viewerKind, sourceClientId, deviceName);

            return Result<Guid>.Ok(sessionId);
        }
        catch (OperationCanceledException)
        {
            return Result<Guid>.Fail("The video session request was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating video session for client {ClientId}", sourceClientId);
            return Result<Guid>.Fail(ex.Message);
        }
    }

    // The publisher went, or was replaced, before it had started this session. If it was only slow, it has the
    // camera open by the end, and has to let go of it.
    private async Task AbandonStartAsync(SessionState session, Task starting)
    {
        _logger.LogInformation("Video session {SessionId} left the old video publisher for client {ClientId}, which hadn't started it.", session.SessionId, session.SourceClientId);

        try
        {
            await starting;
            await session.Publisher.EndSessionAsync(session.SessionId);
        }
        // The page can drop off just long enough to lose the call, and be showing its camera to others again.
        catch (Exception ex) when (!session.Publisher.HasGone && IsCurrent(session.Publisher))
        {
            _logger.LogWarning(ex, "Video session {SessionId} never started, but the video publisher for client {ClientId} is back.", session.SessionId, session.SourceClientId);
            await LetGoOfCameraAsync(session);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The old video publisher for client {ClientId} has gone.", session.SourceClientId);
            UnregisterPublisher(session.Publisher);
        }
    }

    // Only the page's answer may have been lost, leaving it with the camera open for a viewer that gave up.
    private async Task LetGoOfCameraAsync(SessionState session)
    {
        try
        {
            await session.Publisher.EndSessionAsync(session.SessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publisher for video session {SessionId} could not be notified of session end.", session.SessionId);
        }
    }

    private bool IsCurrent(IVideoPublisherHandle publisher) =>
        _publishers.TryGetValue(publisher.ClientId, out IVideoPublisherHandle? current) && ReferenceEquals(current, publisher);

    private async Task<IVideoPublisherHandle?> WaitForPublisherAsync(Guid sourceClientId, CancellationToken cancellationToken)
    {
        PublisherLaunch mine = new();
        PublisherLaunch launch = _launches.GetOrAdd(sourceClientId, mine);

        if (ReferenceEquals(launch, mine))
        {
            _ = LaunchPublisherAsync(sourceClientId, mine);
            return (await mine.Ended.Task.WaitAsync(cancellationToken)).Publisher;
        }

        // Its screen gives up on the camera before long, so joining doesn't make its own wait longer.
        try
        {
            return await JoinLaunchAsync(sourceClientId, launch, cancellationToken).WaitAsync(PublisherStartTimeout, time);
        }
        catch (TimeoutException)
        {
            return PublisherOf(sourceClientId);
        }
    }

    private async Task<IVideoPublisherHandle?> JoinLaunchAsync(Guid sourceClientId, PublisherLaunch launch, CancellationToken cancellationToken)
    {
        (IVideoPublisherHandle? publisher, bool timedOut) = await launch.Ended.Task.WaitAsync(cancellationToken);

        if (publisher is not null || !timedOut)
        {
            return publisher;
        }

        // It joined a wait that was already partly over, so it stays for the next: its own, or
        // shared with the others that joined.
        PublisherLaunch mine = new();
        launch = _launches.GetOrAdd(sourceClientId, mine);

        if (ReferenceEquals(launch, mine))
        {
            _ = LaunchPublisherAsync(sourceClientId, mine);
        }

        return (await launch.Ended.Task.WaitAsync(cancellationToken)).Publisher;
    }

    // Not tied to the viewer that asked first, who can leave while others wait. Never throws.
    private async Task LaunchPublisherAsync(Guid sourceClientId, PublisherLaunch launch)
    {
        IVideoPublisherHandle? publisher = null;
        bool timedOut = false;

        try
        {
            // One may have registered since the viewer looked.
            publisher = PublisherOf(sourceClientId);

            if (publisher is null && await SendStartCommandAsync(sourceClientId))
            {
                publisher = await launch.Registered.Task.WaitAsync(PublisherStartTimeout, time);
            }
        }
        catch (TimeoutException)
        {
            publisher = PublisherOf(sourceClientId);
            timedOut = publisher is null;

            if (timedOut)
            {
                _logger.LogWarning("Timed out waiting for video publisher on client {ClientId}", sourceClientId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't request video publisher on client {ClientId}", sourceClientId);
        }

        _launches.TryRemove(KeyValuePair.Create(sourceClientId, launch));
        launch.Ended.TrySetResult((publisher, timedOut));
    }

    private IVideoPublisherHandle? PublisherOf(Guid clientId) =>
        _publishers.TryGetValue(clientId, out IVideoPublisherHandle? publisher) && !publisher.HasGone ? publisher : null;

    private async Task<bool> SendStartCommandAsync(Guid sourceClientId)
    {
        // The publisher page presents this token to RegisterPublisher; only a client that
        // received the command over its hub connection can produce it.
        string publisherToken = _tokenService.IssuePublisherToken(sourceClientId);

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        IClientService clientService = scope.ServiceProvider.GetRequiredService<IClientService>();

        Result<bool> startResult = await clientService.StartVideoPublisherOnClientAsync(sourceClientId, publisherToken);

        if (!startResult.IsSuccess)
        {
            _logger.LogWarning("Could not request video publisher on client {ClientId}: {Error}", sourceClientId, startResult.Error);
        }

        return startResult.IsSuccess;
    }

    public Task PublisherSendOfferAsync(Guid sessionId, string sdpOffer)
    {
        if (_sessions.TryGetValue(sessionId, out SessionState? session))
        {
            // Not awaited: the publisher's StartSessionAsync waits for this method, and a viewer whose
            // page has gone takes a minute to fail. Waiting for it made the publisher look dead.
            session.Offered = true;

            // Its start may have been abandoned in between.
            if (_sessions.ContainsKey(sessionId))
            {
                _ = DeliverOfferAsync(session, sdpOffer);
            }
        }

        return Task.CompletedTask;
    }

    private async Task DeliverOfferAsync(SessionState session, string sdpOffer)
    {
        try
        {
            await session.Viewer.ReceiveOfferAsync(session.SessionId, sdpOffer);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Viewer for video session {SessionId} didn't answer; ending session.", session.SessionId);
            await EndUnansweredSessionAsync(session);
        }
    }

    // CreateSession has usually returned by now, so telling the viewer is how one that is still there
    // finds out and tries again. Its offer and candidates often fail together: whichever ends the
    // session tells it.
    private async Task EndUnansweredSessionAsync(SessionState session)
    {
        session.FailedWith ??= "The picture couldn't be started on this screen.";

        if (await TryEndSessionAsync(session.SessionId))
        {
            await NotifyViewerSessionEndedAsync(session, session.FailedWith);
        }
    }

    public async Task PublisherSendIceCandidateAsync(Guid sessionId, string candidateJson)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionState? session))
        {
            return;
        }

        try
        {
            await session.Viewer.ReceiveIceCandidateAsync(sessionId, candidateJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Viewer for video session {SessionId} is unreachable; ending session.", sessionId);
            await EndUnansweredSessionAsync(session);
        }
    }

    public Task PublisherReportSessionErrorAsync(Guid sessionId, string error)
    {
        if (!_sessions.TryRemove(sessionId, out SessionState? session))
        {
            return Task.CompletedTask;
        }

        error = string.IsNullOrWhiteSpace(error) ? "The video source could not be started."
            : error == RawCameraStartError ? CameraStartError
            : error;

        session.FailedWith = error;
        kioskEvents.CameraLost(session.SourceClientId, session.DeviceName);

        _logger.LogWarning("Video session {SessionId} failed on the publisher: {Error}", sessionId, error);

        // Not awaited, for the same reason as the offer: the publisher is waiting for this method.
        _ = NotifyViewerSessionEndedAsync(session, error);

        return Task.CompletedTask;
    }

    public void PublisherReportFirstFrame(Guid sessionId, string detail)
    {
        if (_sessions.TryGetValue(sessionId, out SessionState? session))
        {
            // Not awaited, for the same reason as the offer: the publisher is waiting for this method.
            _ = TellViewerFirstFrameAsync(session, detail);
        }
    }

    private async Task TellViewerFirstFrameAsync(SessionState session, string detail)
    {
        try
        {
            await session.Viewer.FirstFrameAsync(session.SessionId, detail);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Viewer for video session {SessionId} could not be told about its first frame.", session.SessionId);
        }
    }

    public int GetActiveSessionCount(Guid clientId)
    {
        return _sessions.Values.Count(x => x.SourceClientId == clientId);
    }

    public async Task ViewerSendAnswerAsync(Guid sessionId, string sdpAnswer)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionState? session))
        {
            return;
        }

        try
        {
            await session.Publisher.ReceiveAnswerAsync(sessionId, sdpAnswer);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publisher for video session {SessionId} is unreachable; ending session.", sessionId);
            await FailSessionAsync(sessionId, "The video publisher is no longer reachable.");
        }
    }

    public async Task ViewerSendIceCandidateAsync(Guid sessionId, string candidateJson)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionState? session))
        {
            return;
        }

        try
        {
            await session.Publisher.ReceiveIceCandidateAsync(sessionId, candidateJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publisher for video session {SessionId} is unreachable; ending session.", sessionId);
            await FailSessionAsync(sessionId, "The video publisher is no longer reachable.");
        }
    }

    public Task EndSessionAsync(Guid sessionId) => TryEndSessionAsync(sessionId);

    // False when it had already ended.
    private async Task<bool> TryEndSessionAsync(Guid sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out SessionState? session))
        {
            return false;
        }

        _logger.LogInformation("Video session {SessionId} ended", sessionId);

        try
        {
            await session.Publisher.EndSessionAsync(sessionId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Publisher for video session {SessionId} could not be notified of session end.", sessionId);
        }

        return true;
    }

    private async Task FailSessionAsync(Guid sessionId, string error)
    {
        if (!_sessions.TryRemove(sessionId, out SessionState? session))
        {
            return;
        }

        await NotifyViewerSessionEndedAsync(session, error);
    }

    private async Task NotifyViewerSessionEndedAsync(SessionState session, string? error)
    {
        try
        {
            await session.Viewer.SessionEndedAsync(session.SessionId, error);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Viewer for video session {SessionId} could not be notified of session end.", session.SessionId);
        }
    }
}
