using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>Tells the runner a show has a new published revision, so screens playing it pick it up.</summary>
public interface IShowPublishEvents
{
    /// <summary>showId. Raised after the new revision is saved.</summary>
    event Action<Guid>? ShowPublished;

    void RaisePublished(Guid showId);
}

public sealed class ShowPublishEvents(ILogger<ShowPublishEvents> logger) : IShowPublishEvents
{
    public event Action<Guid>? ShowPublished;

    public void RaisePublished(Guid showId)
    {
        // Each subscriber on its own, so one that throws can't stop the others hearing or fail the publish.
        foreach (Action<Guid> handler in ShowPublished?.GetInvocationList().Cast<Action<Guid>>() ?? [])
        {
            try
            {
                handler(showId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A listener failed handling the publish of show {ShowId}", showId);
            }
        }
    }
}
