using Lanyard.Shared.DTO;
using Microsoft.AspNetCore.SignalR.Client;

namespace Lanyard.Client.SignalR;

public interface ISignalRClient
{
    Task Connect(List<Action<HubConnection>> registrations);
    Task SendLaserGameStatusAsync(LaserGameStatusDTO status);
    Task<string> IssueKioskTokenAsync();

    bool IsConnected { get; }

    /// <summary>
    /// Raised with true when the hub connects or reconnects, and false when it drops. The kiosk's
    /// offline fallback watches this to decide when the server is unreachable.
    /// </summary>
    event Action<bool>? ConnectionStateChanged;

    /// <summary>
    /// Raised each time the server has acknowledged what the music is doing on a new connection.
    /// Only from then does a server that has just restarted know this kiosk's music queue. Doesn't
    /// wait for the lists of screens and devices, any of which can get stuck.
    /// </summary>
    event Action? MusicStatusSent;

    /// <summary>Sends a heartbeat. True when the server stored it.</summary>
    Task<bool> ReportKioskHealthAsync(KioskHealthReportDTO report);

    /// <summary>Tells the server what recording or replay is doing. Skipped while disconnected.</summary>
    Task ReportPacketCaptureStateAsync(PacketCaptureStateDTO state);

    /// <summary>Sends the answer to a question about what this kiosk keeps. Skipped while disconnected.</summary>
    Task SendKioskHistoryAsync(KioskHistoryReplyDTO reply);
}
