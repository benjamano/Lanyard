using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Lanyard.Application.Services;

/// <summary>The windows a connected kiosk has open, asked of the kiosk itself.</summary>
public interface IKioskWindows
{
    IReadOnlyCollection<string> ConnectedIds { get; }

    /// <summary>Fails when the kiosk doesn't answer, or its app is too old to say.</summary>
    Task<Result<List<ClientProjectionWindowDTO>>> ListAsync(string connectionId, CancellationToken cancellationToken);

    /// <summary>
    /// Closes the window on one screen and sends the kiosk its shows, so it opens that one again with a
    /// new token. The kiosk leaves its other screens as they are. Fails if the screen has no show to open.
    /// </summary>
    Task<Result<bool>> OpenAgainAsync(Guid clientId, string connectionId, int displayIndex, CancellationToken cancellationToken);
}

public class KioskWindows(IHubContext<SignalRControlHub> hub, IServiceScopeFactory scopes) : IKioskWindows
{
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(10);

    public IReadOnlyCollection<string> ConnectedIds => SignalRControlHub.ConnectedIds;

    public async Task<Result<List<ClientProjectionWindowDTO>>> ListAsync(string connectionId, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AnswerWithin);

        try
        {
            return Result<List<ClientProjectionWindowDTO>>.Ok(await hub.Clients.Client(connectionId).InvokeAsync<List<ClientProjectionWindowDTO>>(ClientHubMethods.ListProjectionWindows, timeout.Token));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Apps before 1.0.42 have no such method; any other may have just gone.
            return Result<List<ClientProjectionWindowDTO>>.Fail($"The kiosk didn't say what it has open: {ex.Message}");
        }
    }

    public async Task<Result<bool>> OpenAgainAsync(Guid clientId, string connectionId, int displayIndex, CancellationToken cancellationToken)
    {
        // Read before anything is closed: a window closed with nothing to send leaves the Windows desktop.
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IClientService clients = scope.ServiceProvider.GetRequiredService<IClientService>();
        Result<IEnumerable<ClientProjectionSettings>> settings = await clients.GetClientProjectionSettingsAsync(clientId);

        if (!settings.IsSuccess || settings.Data is null)
        {
            return Result<bool>.Fail($"Couldn't read the kiosk's shows: {settings.Error}");
        }

        Result<IEnumerable<ClientProjectionSettingsDTO>> shows = clients.ConvertIntoClientProjectionSettingsDTO(settings.Data);

        if (!shows.IsSuccess || shows.Data?.Any(x => x.DisplayIndex == displayIndex) != true)
        {
            return Result<bool>.Fail(shows.Error ?? "There's no show to open there.");
        }

        // The kiosk handles its messages in order, one at a time.
        ISingleClientProxy kiosk = hub.Clients.Client(connectionId);
        await kiosk.SendAsync("CloseTemporaryProjectionWindow", displayIndex, cancellationToken);
        await kiosk.SendAsync("ReceiveProjectionPrograms", shows.Data, CancellationToken.None);

        return Result<bool>.Ok(true);
    }
}
