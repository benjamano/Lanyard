using Lanyard.Infrastructure.DTO;

namespace Lanyard.Application.Services.VideoStreaming;

/// <summary>
/// Implemented by the publisher Blazor page's circuit on the video source machine.
/// All methods may be invoked from other circuits' threads; implementations must
/// marshal onto their own circuit via ComponentBase.InvokeAsync.
/// </summary>
public interface IVideoPublisherHandle
{
    Guid ClientId { get; }

    /// <summary>
    /// The page's browser has been away too long to be coming back, as when its kiosk loses power.
    /// Calls to it hang for a minute before they fail, and the page is kept for longer than that.
    /// </summary>
    bool HasGone => false;

    Task StartSessionAsync(Guid sessionId, string deviceName, bool enableAudio, int idealWidth, int idealHeight);
    Task ReceiveAnswerAsync(Guid sessionId, string sdpAnswer);
    Task ReceiveIceCandidateAsync(Guid sessionId, string candidateJson);
    Task EndSessionAsync(Guid sessionId);
}

/// <summary>
/// Implemented by the kiosk viewer component's circuit. Same threading rules as
/// <see cref="IVideoPublisherHandle"/>.
/// </summary>
public interface IVideoViewerHandle
{
    Task ReceiveOfferAsync(Guid sessionId, string sdpOffer);
    Task ReceiveIceCandidateAsync(Guid sessionId, string candidateJson);
    Task SessionEndedAsync(Guid sessionId, string? error);

    /// <summary>
    /// What the camera's first real frame was, in the publisher page's words ("first frame 1920x1080…").
    /// Can come before the call that created the session returns.
    /// </summary>
    Task FirstFrameAsync(Guid sessionId, string detail) => Task.CompletedTask;
}

/// <summary>
/// Server-side relay for WebRTC signaling between a publisher page (video source client)
/// and kiosk viewer components, each connected via their own Blazor circuit.
/// </summary>
public interface IVideoStreamSignalingService
{
    // Publisher circuit
    bool RegisterPublisher(IVideoPublisherHandle publisher, string? publisherToken);
    void UnregisterPublisher(IVideoPublisherHandle publisher);
    Task PublisherSendOfferAsync(Guid sessionId, string sdpOffer);
    Task PublisherSendIceCandidateAsync(Guid sessionId, string candidateJson);
    Task PublisherReportSessionErrorAsync(Guid sessionId, string error);
    void PublisherReportFirstFrame(Guid sessionId, string detail);
    int GetActiveSessionCount(Guid clientId);

    // Viewer circuit
    Task<Result<Guid>> CreateSessionAsync(Guid sourceClientId, Guid viewingClientId, string? viewerToken,
        string deviceName, bool enableAudio, int idealWidth, int idealHeight, IVideoViewerHandle viewer,
        CancellationToken cancellationToken);

    /// <summary>
    /// Opens a preview session for a staff member watching a capture source (Clients page
    /// "Live camera"). There is no viewer token: call this only from a circuit that has already
    /// passed the Admin route check and confirmed the source client belongs to the caller's
    /// company. Blazor Server exposes no client-callable endpoint for it.
    /// </summary>
    Task<Result<Guid>> CreateStaffSessionAsync(Guid sourceClientId, string deviceName, bool enableAudio,
        int idealWidth, int idealHeight, IVideoViewerHandle viewer, CancellationToken cancellationToken);
    Task ViewerSendAnswerAsync(Guid sessionId, string sdpAnswer);
    Task ViewerSendIceCandidateAsync(Guid sessionId, string candidateJson);
    Task EndSessionAsync(Guid sessionId);
}
