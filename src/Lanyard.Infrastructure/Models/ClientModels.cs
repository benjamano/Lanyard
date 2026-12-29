using Lanyard.Infrastructure.Enum;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.Enum;
using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

public class Client : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;

    public string? MostRecentConnectionId { get; set; }
    public string? MostRecentIpAddress { get; set; }

    public DateTime? LastLogin { get; set; }
    public DateTime? LastUpdateDate { get; set; }

    // Only written on a clean SignalR disconnect - a hard server kill never runs
    // OnDisconnectedAsync - so consumers fall back to LastLogin rather than reading
    // null as "has never been offline".
    public DateTime? LastDisconnectDate { get; set; }

    public DateTime CreateDate { get; set; }

    public int MusicCacheLimitMb { get; set; } = 500;

    // Which venue the kiosk is in, so it follows that location's music schedule. Null until an
    // Admin assigns one. Only ClientService.SetClientLocationAsync writes it.
    public int? LocationId { get; set; }
    public Location? Location { get; set; }

    // The party room this kiosk's screen is in (matched to PartyBooking.Room, ignoring case and
    // extra spaces), so its party live text shows that room's party. Null = the whole location.
    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public string? PartyRoom { get; set; }

    // Set when someone changes the music by hand while the location's schedule is on: the
    // schedule leaves this kiosk alone until then (the start of its next part of the day). Kept in
    // the database so a server restart doesn't undo a manager's choice. Only MusicScheduleEngine
    // writes it.
    public DateTime? MusicScheduleOverrideUntilUtc { get; set; }

    // Offline fallback: when the kiosk can't reach the server for OfflineAfterSeconds, its screens
    // play their last-known program from a local cache of up to ProjectionCacheLimitMb.
    // Defaults match KioskOfflineLimits (Lanyard.Shared); the migration seeds existing rows the same.
    public bool OfflineFallbackEnabled { get; set; } = true;
    public int OfflineAfterSeconds { get; set; } = 30;
    public int ProjectionCacheLimitMb { get; set; } = 2048;

    public bool AutoRestartEnabled { get; set; } = false;
    public RestartIntervalUnit AutoRestartIntervalUnit { get; set; } = RestartIntervalUnit.Day;
    public int AutoRestartIntervalCount { get; set; } = 1;
    public TimeOnly AutoRestartTimeOfDay { get; set; } = new TimeOnly(4, 0);

    // The self-test it runs every night, off until an Admin turns it on. After the scheduled restart,
    // or at NightlyTestTime if there isn't one. Only KioskSelfTestService.SetNightlyAsync and the
    // nightly test itself write these.
    public bool NightlyTestEnabled { get; set; }
    public bool NightlyTestAfterRestart { get; set; } = true;
    public TimeOnly NightlyTestTime { get; set; } = new TimeOnly(4, 30);
    public SelfTestParts NightlyTestParts { get; set; }

    // Tests due up to here are done with, so one never runs twice.
    public DateTime? NightlyTestHandledUtc { get; set; }

    // Windows endpoint ID of the output device the client keeps as its default. The name is
    // kept alongside it so the setting still reads sensibly while the device is unplugged, and
    // so the client can fall back to a name match if the endpoint comes back under a new ID.
    public string? PreferredAudioDeviceId { get; set; }
    public string? PreferredAudioDeviceName { get; set; }

    // The music equaliser, in dB (-12 to +12, 0 is flat). Only ClientService.SetClientEqualiserAsync
    // writes these, so a stale Client written back by UpdateClientAsync can't undo a change.
    public int EqBassDb { get; set; }
    public int EqMidDb { get; set; }
    public int EqTrebleDb { get; set; }

    // The Velopack version the kiosk said it was running when it last connected. Null means it
    // has never reported one - every client older than 1.0.41, which doesn't send it. Kept when
    // a connection arrives without a version, so an old build reconnecting can't blank it.
    [MaxLength(ClientVersionFormat.MaxLength)]
    public string? ReportedClientVersion { get; set; }
    public DateTime? ClientVersionReportedAt { get; set; }

    // Which version this kiosk should update to - see ClientUpdateRing. Only an Admin of the
    // client's own company sets these (ClientUpdatePolicyService, through the tenant filter);
    // nothing the kiosk sends can change them.
    public ClientUpdateRing UpdateRing { get; set; } = ClientUpdateRing.Stable;

    [MaxLength(ClientVersionFormat.MaxLength)]
    public string? PinnedClientVersion { get; set; }

    // How the kiosk authenticated on its latest hub connection. Null until it connects once after
    // per-kiosk credentials shipped. Only SignalRControlHub.OnConnectedAsync writes it.
    public ClientAuthMethod? LastAuthMethod { get; set; }

    // Staff signing in on this kiosk's screens. Off until an Admin switches it on; which screens ask
    // for it is ClientProjectionSettings.SignInMode. A stale Client written back by
    // UpdateClientAsync can't undo these.
    public bool SignInEnabled { get; set; }
    public bool SignInWithPin { get; set; } = true;
    public bool SignInWithQr { get; set; }

    // Signed out after this long without a touch, mouse move or key press.
    public int SignInIdleMinutes { get; set; } = 2;

    public List<ClientCredential> Credentials { get; set; } = [];
}

/// <summary>
/// A kiosk's own secret, so the server knows which kiosk is calling rather than trusting the id it
/// claims. Only a SHA-256 hash is kept: the raw value goes to the kiosk once, when it is issued.
/// A kiosk has at most one active credential (ActivatedUtc set) plus, while a rotation is waiting
/// for the kiosk to confirm it saved the new one, one pending credential (ActivatedUtc null).
/// Never deleted: revoking sets RevokedUtc and IsActive = false, which keeps the history.
/// </summary>
public class ClientCredential
{
    public Guid Id { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    [MaxLength(64)]
    public string SecretHash { get; set; } = string.Empty;

    public ClientCredentialSource Source { get; set; }

    public DateTime CreatedUtc { get; set; }

    // The Admin who paired or rotated it. Null when a kiosk exchanged the legacy shared secret.
    [MaxLength(450)]
    public string? CreatedByUserId { get; set; }

    public DateTime? ActivatedUtc { get; set; }

    // Throttled (see KioskCredentialService), so it is "roughly when", not an audit trail.
    public DateTime? LastUsedUtc { get; set; }

    public DateTime? RevokedUtc { get; set; }

    [MaxLength(450)]
    public string? RevokedByUserId { get; set; }

    [MaxLength(200)]
    public string? RevokeReason { get; set; }

    public bool IsActive { get; set; } = true;
}

/// <summary>
/// A kiosk asking to be paired. The kiosk shows the pairing code on its screen; an Admin types it
/// in, picks a name and location, and the kiosk then collects its own credential (minted at that
/// moment, so the raw credential is never stored). Not company-owned: nobody knows the company
/// until an Admin approves it, so only KioskEnrolmentService reads it, through the system factory.
/// Rows are kept (status moves on) rather than deleted.
/// </summary>
public class ClientEnrolmentRequest
{
    public Guid Id { get; set; }

    // The id the kiosk generated for itself. Becomes the Client's id when approved.
    public Guid ClientId { get; set; }

    // SHA-256 of the normalised code (upper case, no dash). The code is short-lived and only
    // useful while Pending, and is still not kept in plain text.
    [MaxLength(64)]
    public string PairingCodeHash { get; set; } = string.Empty;

    // SHA-256 of the random token the kiosk polls with, so only that kiosk can collect the credential.
    [MaxLength(64)]
    public string PollTokenHash { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? MachineName { get; set; }

    [MaxLength(ClientVersionFormat.MaxLength)]
    public string? ReportedVersion { get; set; }

    [MaxLength(64)]
    public string? RequestIp { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }

    public ClientEnrolmentStatus Status { get; set; }

    [MaxLength(450)]
    public string? DecidedByUserId { get; set; }
    public DateTime? DecidedUtc { get; set; }

    public int? ApprovedCompanyId { get; set; }
}

/// <summary>
/// The latest health report a kiosk sent over the hub. One row per kiosk, overwritten on every
/// heartbeat - there is deliberately no history. A kiosk with no row has never reported (it runs
/// a client too old to send heartbeats), which is shown differently from a silent one.
/// </summary>
public class ClientHealthSnapshot
{
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public DateTime FirstHeartbeatUtc { get; set; }
    public DateTime LastHeartbeatUtc { get; set; }

    public string? ClientVersion { get; set; }

    public DateTime ProcessStartedUtc { get; set; }
    public long MachineUptimeSeconds { get; set; }

    public double? CpuPercent { get; set; }
    public double? MemoryPercent { get; set; }

    public long? SystemDriveFreeBytes { get; set; }
    public long? SystemDriveTotalBytes { get; set; }

    public bool DmxConfigured { get; set; }
    public bool DmxOpen { get; set; }

    public bool? PreferredAudioDevicePresent { get; set; }

    public bool PacketCaptureConfigured { get; set; }
    public bool PacketCaptureRunning { get; set; }

    public int ProjectionRunningCount { get; set; }

    public bool? OfflineFallbackReady { get; set; }
    public int? OfflineVideosNotCached { get; set; }
    public long? OfflineCacheBytes { get; set; }
    public DateTime? OfflineCacheSyncedUtc { get; set; }
    public DateTime? LastOfflineStartedUtc { get; set; }
    public DateTime? LastOfflineEndedUtc { get; set; }

    // Alert state, written only by KioskAlertMonitorHostedService (heartbeats never touch it). Kept
    // in the database so a redeploy neither repeats an alert nor forgets to say a kiosk is back.

    /// <summary>
    /// Set once an "offline" alert has gone out: when that outage started, so "back online" can say
    /// how long it lasted. Cleared once the kiosk is back.
    /// </summary>
    public DateTime? OfflineAlertedSinceUtc { get; set; }

    /// <summary>When the kiosk was first seen degraded this time; cleared once it's healthy.</summary>
    public DateTime? DegradedSinceUtc { get; set; }

    /// <summary>The problems already alerted for, one per line, so only a new one alerts again.</summary>
    [MaxLength(500)]
    public string? AttentionAlertReasons { get; set; }
}

/// <summary>
/// One hardware self-test of a kiosk, run by an Admin or every night, with the checklist the kiosk
/// sent back. A nightly test that couldn't start is kept too, as Skipped with the reason in Error. Kept for <c>KioskSelfTestOptions.RetentionDays</c>, then purged. Runs where the
/// kiosk never answered are kept too, because "it didn't respond" is useful history.
/// </summary>
public class ClientSelfTestRun : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    // Nullable so a GDPR erasure can clear it; the name is read through the link, never copied.
    public string? RequestedByUserId { get; set; }
    public UserProfile? RequestedByUser { get; set; }

    public DateTime RequestedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public ClientSelfTestStatus Status { get; set; }

    [StringLength(500)]
    public string? Error { get; set; }

    [StringLength(ClientVersionFormat.MaxLength)]
    public string? ClientVersion { get; set; }

    public bool FlashRequested { get; set; }

    // The nightly test, rather than one somebody ran.
    public bool IsNightly { get; set; }

    // What was picked. Null for a run from before anything could be: those tested everything but the camera.
    public SelfTestParts? Parts { get; set; }

    public List<ClientSelfTestCheck> Checks { get; set; } = [];
}

/// <summary>One row of a self-test's checklist, as the kiosk reported it.</summary>
public class ClientSelfTestCheck
{
    public Guid Id { get; set; }

    public Guid RunId { get; set; }
    public ClientSelfTestRun? Run { get; set; }

    // The kiosk's order, which groups checks by hardware.
    public int SortOrder { get; set; }

    // A Lanyard.Shared.Kiosk.SelfTestCheckKeys value.
    [StringLength(50)]
    public string Key { get; set; } = string.Empty;

    public SelfTestOutcome Outcome { get; set; }

    // A Lanyard.Shared.Kiosk.SelfTestCodes value.
    [StringLength(50)]
    public string? Code { get; set; }

    [StringLength(300)]
    public string? Detail { get; set; }
}

public class ClientProjectionSettings
{
    public Guid Id { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public int DisplayIndex { get; set; } = 0;

    public Guid ProjectionProgramId { get; set; }
    public ProjectionProgram? ProjectionProgram { get; set; }

    //UNUSED
    public bool IsFullScreen { get; set; } = true;
    //UNUSED
    public bool IsBorderless { get; set; } = true;

    public bool IsDarkTheme { get; set; }
    public bool ShowDebugMode { get; set; }

    public int RepeatNumberOfTimes { get; set; } = 0;
    public bool RepeatInfinitely { get; set; } = true;

    public int? Width { get; set; }
    public int? Height { get; set; }

    public bool IsActive { get; set; }

    // What this screen shows with nobody signed in. Off (no sign-in) unless an Admin chooses otherwise.
    public KioskSignInMode SignInMode { get; set; } = KioskSignInMode.Off;

    // Whether somebody standing at the screen can press things on it. Without a touchscreen or
    // mouse there is no typing a PIN and no seeing whether the screen is in use.
    public bool HasInput { get; set; } = true;

    // The display's channel: ProjectionProgramId is the show it plays when no slot covers the time.
    public virtual List<ClientProjectionScheduleSlot> ScheduleSlots { get; set; } = [];
}

/// <summary>
/// A daypart on a display's channel: on these days, between these times (venue time), the display
/// plays this show instead of its usual one. The first matching slot by SortOrder wins. An end
/// before the start runs past midnight into the next morning.
/// </summary>
public class ClientProjectionScheduleSlot
{
    public Guid Id { get; set; }

    public Guid ClientProjectionSettingsId { get; set; }
    public ClientProjectionSettings? ClientProjectionSettings { get; set; }

    public Guid ProjectionProgramId { get; set; }
    public ProjectionProgram? ProjectionProgram { get; set; }

    /// <summary>Lanyard.Shared.Projection.Shows.ShowDays flags.</summary>
    public int Days { get; set; }

    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }

    public int SortOrder { get; set; }

    public bool IsActive { get; set; } = true;
}

public class ClientAvailableScreen
{
    public Guid Id { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public required string Name { get; set; }

    public int Width { get; set; }
    public int Height { get; set; }

    public int Index { get; set; }

    public bool IsActive { get; set; }
}

public class ClientAvailableVideoDevice
{
    public Guid Id { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public Guid DeviceId { get; set; }
    public string DeviceName { get; set; } = string.Empty;

    public bool IsActive { get; set; }
}

public class ClientAvailableAudioDevice
{
    public Guid Id { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;

    public bool IsActive { get; set; }
}
