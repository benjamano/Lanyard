using Lanyard.Application.Services.Common;
using Microsoft.Extensions.Configuration;

namespace Lanyard.Application.Services.Clients;

/// <summary>
/// Thresholds for judging kiosk health from heartbeats, bound from "Kiosks:Health".
/// </summary>
public class KioskHealthOptions
{
    public const string SectionName = "Kiosks:Health";

    /// <summary>
    /// How often kiosks send a heartbeat. The client sends on a fixed 30 s timer
    /// (KioskHealthReporter.Interval); this must match it, or every kiosk looks unresponsive.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 30;

    /// <summary>Heartbeats missed in a row before a kiosk shows as unresponsive.</summary>
    public int MissedBeatsBeforeUnresponsive { get; set; } = 3;

    /// <summary>How much longer an unresponsive kiosk has to stay silent before it counts as offline.</summary>
    public int OfflineAfterMinutes { get; set; } = 5;

    public double MinFreeDiskGb { get; set; } = 5;
    public double MinFreeDiskPercent { get; set; } = 10;
    public double HighCpuPercent { get; set; } = 90;
    public double HighMemoryPercent { get; set; } = 90;

    /// <summary>Whether managers are notified when a kiosk goes offline or needs attention.</summary>
    public bool AlertsEnabled { get; set; } = true;

    /// <summary>How long a kiosk has to stay degraded before anyone is told.</summary>
    public int NeedsAttentionAfterMinutes { get; set; } = 10;

    /// <summary>Settings that couldn't be read, and what is used instead. Logged at start-up.</summary>
    public IReadOnlyList<MistypedSetting> Mistyped { get; private set; } = [];

    public void Read(IConfigurationSection section)
    {
        ForgivingSettings settings = new(section);
        HeartbeatIntervalSeconds = settings.Number(nameof(HeartbeatIntervalSeconds), HeartbeatIntervalSeconds);
        MissedBeatsBeforeUnresponsive = settings.Number(nameof(MissedBeatsBeforeUnresponsive), MissedBeatsBeforeUnresponsive);
        OfflineAfterMinutes = settings.Number(nameof(OfflineAfterMinutes), OfflineAfterMinutes);
        MinFreeDiskGb = settings.Decimal(nameof(MinFreeDiskGb), MinFreeDiskGb);
        MinFreeDiskPercent = settings.Decimal(nameof(MinFreeDiskPercent), MinFreeDiskPercent);
        HighCpuPercent = settings.Decimal(nameof(HighCpuPercent), HighCpuPercent);
        HighMemoryPercent = settings.Decimal(nameof(HighMemoryPercent), HighMemoryPercent);
        AlertsEnabled = settings.YesNo(nameof(AlertsEnabled), AlertsEnabled);
        NeedsAttentionAfterMinutes = settings.Number(nameof(NeedsAttentionAfterMinutes), NeedsAttentionAfterMinutes);
        Mistyped = settings.Mistyped;
    }

    public TimeSpan NeedsAttentionAfter => TimeSpan.FromMinutes(NeedsAttentionAfterMinutes);

    public TimeSpan UnresponsiveAfter => TimeSpan.FromSeconds(HeartbeatIntervalSeconds * MissedBeatsBeforeUnresponsive);

    public TimeSpan OfflineAfter => UnresponsiveAfter + TimeSpan.FromMinutes(OfflineAfterMinutes);
}
