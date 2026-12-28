using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;

namespace Lanyard.Application.Services.Clients;

/// <summary>A restart worked out from two health reports, one from either side of it.</summary>
public record KioskRestart(DateTime AtUtc, bool WholePc, KioskEventCause? Cause)
{
    // The database keeps times to the microsecond, so the same start never compares as equal.
    private static readonly TimeSpan SameStart = TimeSpan.FromSeconds(2);

    /// <summary>Null when the kiosk app is still in the run the last report came from.</summary>
    public static KioskRestart? Find(ClientHealthSnapshot last, KioskHealthReportDTO report, DateTime nowUtc)
    {
        DateTime started = DateTime.SpecifyKind(report.ProcessStartedUtc, DateTimeKind.Utc);

        if ((started - last.ProcessStartedUtc).Duration() < SameStart)
        {
            return null;
        }

        bool wholePc = nowUtc.AddSeconds(-Math.Max(0, report.MachineUptimeSeconds)) > last.LastHeartbeatUtc;

        // The start is by the kiosk's clock, which may be wrong. The restart was between the reports.
        DateTime at = started > last.LastHeartbeatUtc && started <= nowUtc ? started : nowUtc;

        return new KioskRestart(at, wholePc, CauseOf(report.LastExit, wholePc));
    }

    private static KioskEventCause? CauseOf(KioskLastExit? exit, bool wholePc) => exit switch
    {
        KioskLastExit.Requested => KioskEventCause.Requested,
        KioskLastExit.Update => KioskEventCause.Update,

        // Windows stops the app without letting it leave a note, so these say nothing about why the PC restarted.
        KioskLastExit.Unexpected when !wholePc => KioskEventCause.Unexpected,
        KioskLastExit.Closed when !wholePc => KioskEventCause.Closed,
        _ => null
    };
}
