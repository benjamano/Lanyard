using System.Diagnostics;
using Lanyard.Client.Diagnostics;
using Lanyard.Client.SignalR;
using Lanyard.Shared.Diagnostics;
using Lanyard.Shared.DTO;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.History;
using Lanyard.Shared.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace Lanyard.Client.Controllers;

/// <summary>
/// Answers the server's questions about what this kiosk keeps on its disk. The hub handler only says
/// whether it will look: the SignalR client handles the server's messages one at a time, so reading
/// files in it would hold up music and lights.
/// </summary>
public class KioskHistoryController(ISignalRClient signalRClient, ILaserGameRecorder games, ILogger<KioskHistoryController> logger)
{
    // Under the time the server waits for an answer.
    private static readonly TimeSpan SearchFor = TimeSpan.FromSeconds(10);

    // One at a time, so nobody can keep the disk busy by asking over and over.
    private int _busy;

    public void Register(HubConnection connection)
    {
        connection.On<KioskHistoryRequestDTO, bool>(ClientHubMethods.RequestKioskHistory, request =>
        {
            if (request == null || Interlocked.Exchange(ref _busy, 1) != 0)
            {
                return false;
            }

            _ = Task.Run(() => AnswerAsync(request));

            return true;
        });
    }

    private async Task AnswerAsync(KioskHistoryRequestDTO request)
    {
        try
        {
            KioskHistoryReplyDTO reply = new() { RequestId = request.RequestId };

            try
            {
                await LookAsync(request, reply);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Couldn't read what the server asked for from this kiosk's disk");
                reply.Error = "The kiosk couldn't read its files. Try again in a minute.";
            }

            await signalRClient.SendKioskHistoryAsync(reply);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't send the server what it asked for from this kiosk's disk");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private async Task LookAsync(KioskHistoryRequestDTO request, KioskHistoryReplyDTO reply)
    {
        long started = Stopwatch.GetTimestamp();
        bool KeepGoing() => Stopwatch.GetElapsedTime(started) < SearchFor;

        if (request.Log is KioskLogSearchDTO search)
        {
            logger.LogInformation("Searching this kiosk's log for the server");
            reply.Log = KioskLogReader.Search(KioskLog.Writer.FolderPath, search, KeepGoing);
            reply.Log.LinesNotSaved = KioskLog.Writer.Lost;
            reply.Log.ClientVersion = ClientDiagnosticsController.GetClientVersion();
        }
        else if (request.Games is LaserGameSearchDTO gameSearch)
        {
            reply.Games = LaserGameHistoryReader.List(games.FolderPath, gameSearch, KeepGoing);
            reply.Games.Problem = games.Problem;
        }
        else if (request.Packets is LaserPacketSearchDTO packetSearch)
        {
            using CancellationTokenSource timeout = new(SearchFor);

            try
            {
                reply.Packets = await LaserGameHistoryReader.ReadPacketsAsync(games.FolderPath, packetSearch, timeout.Token);
                reply.Error = reply.Packets is null ? "The kiosk doesn't have that game any more." : null;
            }
            catch (LaserCaptureFormatException ex)
            {
                logger.LogWarning("Laser game {GameId} can't be read: {Error}", packetSearch.GameId, ex.Message);
                reply.Error = "The kiosk's recording of that game is damaged.";
            }
        }
        else
        {
            reply.Error = "This kiosk's app is too old for that. Update it and try again.";
        }
    }
}
