using Lanyard.Application.Services.VideoStreaming;

namespace Lanyard.App.Components.Clients;

// One start of a camera, as the signalling service sees it. An offer can arrive before the start
// knows its session's id, so this is how the page tells a replaced start's late offer from its own.
internal sealed class VideoStart(
    int generation,
    Func<int, Guid, string, Task> receiveOffer,
    Func<Guid, string, Task> receiveIceCandidate,
    Func<Guid, string?, Task> sessionEnded) : IVideoViewerHandle
{
    public Task ReceiveOfferAsync(Guid sessionId, string sdpOffer) => receiveOffer(generation, sessionId, sdpOffer);

    public Task ReceiveIceCandidateAsync(Guid sessionId, string candidateJson) => receiveIceCandidate(sessionId, candidateJson);

    public Task SessionEndedAsync(Guid sessionId, string? error) => sessionEnded(sessionId, error);
}
