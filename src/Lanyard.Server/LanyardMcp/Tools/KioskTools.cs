using System.ComponentModel;
using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.Clients;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Audio;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record KioskSummary(
    Guid Id, string Name, int? LocationId, bool Connected, string Health, IReadOnlyList<string> HealthReasons,
    string? Version, string? TargetVersion, string? UpdateProblem, bool ShowSetUp, bool HasLights, bool HasLaserTag, int Cameras);

public record KioskChoice(string Id, string Name, bool Missing);

public record KioskRestartPlan(bool On, string Every, string Unit, string? Time);

public record KioskNightlyTest(bool On, bool AfterRestart, [property: Description("Used when AfterRestart is false")] string? Time, IReadOnlyList<string> Parts);

public record KioskOffline(bool On, string AfterSeconds, string CacheMb);

public record KioskEqualiser(int BassDb, int MidDb, int TrebleDb);

public record KioskLaser(string BoxIp, string SendsToIp, string? NetworkCardId, bool CaptureFilter, bool Promiscuous);

public record KioskScreenBeforeSignIn(int Display, [property: Description("None (no sign-in on this screen), HideEverything, or ChosenWidgets (its dashboards show only the widgets whose onSignInKiosks is Always or SignedOut)")] string BeforeSignIn,
    [property: Description("Whether the screen has one. Without, people can only sign in there with their phone, which needs signInWithQr. Leave out to keep it.")] bool? HasTouchscreenOrMouse = null);

public record KioskStaffSignIn(bool On, bool WithPin, bool WithQr, int SignOutAfterMinutes, IReadOnlyList<KioskScreenBeforeSignIn> Screens);

public record KioskUpdates(string Ring, string? PinnedVersion, string? RunningVersion, string? TargetVersion, string? Problem);

public record KioskSettingsInfo(
    Guid Id, string Name, int? LocationId, string? PartyRoom, KioskRestartPlan AutoRestart, KioskNightlyTest NightlyTest, KioskOffline Offline, string MusicCacheMb,
    string? AudioDeviceId, KioskEqualiser Equaliser, string? DmxDeviceId, KioskStaffSignIn StaffSignIn, KioskLaser LaserTag, KioskUpdates Updates,
    IReadOnlyList<KioskChoice> Locations, IReadOnlyList<KioskChoice> AudioDevices, IReadOnlyList<KioskChoice> DmxDevices, IReadOnlyList<KioskChoice> NetworkCards,
    IReadOnlyList<string> VersionsToPin, List<string> Problems);

public record KioskHealthInfo(
    string Status, IReadOnlyList<string> Reasons, string? LastReport, string? AppStarted, double? CpuPercent, double? MemoryPercent,
    double? DiskFreeGb, bool? DmxOpen, bool? AudioDevicePresent, bool? LaserCaptureRunning, int? ScreensPlaying,
    bool? OfflineReady, int? OfflineVideosMissing, string? LastWentOffline, string? LastCameBack);

public record KioskPersonSignedIn(Guid SignInId, int Display, string Name, string With, string Since);

public record KioskActivityEntry(string At, int Display, [property: Description("Empty when nobody was signed in.")] string? Name, string What);

public record KioskPeople(IReadOnlyList<KioskPersonSignedIn> SignedIn, IReadOnlyList<KioskActivityEntry> Recent, bool HasMore);

public record KioskSignInEntry(string Source, string Created, string? LastUsed, bool Active, string? Retired, string? Reason);

public record KioskDetails(KioskSettingsInfo Settings, bool Connected, KioskHealthInfo? Health, IReadOnlyList<KioskSignInEntry> SignInHistory, IReadOnlyList<string> Cameras);

public record KioskUpdateResult(IReadOnlyList<string> NotSaved, IReadOnlyList<string> Notes, KioskSettingsInfo Settings);

public record KioskMessage(Guid KioskId, string Message);

public record PendingKiosk(string? MachineName, string? Version, string AskedAt, string ExpiresAt, bool AlreadyYours, string? ExistingName, int? ExistingLocationId);

public record IdentifiedScreen(int Display, int NumberShown, string Device, int Width, int Height, bool Main, string? Show, bool Shown, string? Error, bool ChangedSinceLastTime);

public record IdentifyResult(int Seconds, List<IdentifiedScreen> Screens);

public record OfflineScreen(int Display, string Show, int Scenes, int ScenesLeftOut);

public record OfflineFile(string Name, double SizeMb);

public record OfflineContent(bool On, int AfterSeconds, int CacheMb, List<OfflineScreen> Screens, List<OfflineFile> Files, double TotalMb,
    [property: Description("Staff sign in on these, so they only say they can't reach Lanyard.")] List<int> SignInDisplays);

// The Kiosks pages: Admin only, and only the Admin's own company's kiosks.
[McpServerToolType]
[Authorize(Roles = "Admin")]
public class KioskTools(
    IKioskClientListService kioskList,
    IClientService clients,
    IKioskSettingsService settingsService,
    IKioskHealthService healthService,
    IClientUpdatePolicyService updatePolicy,
    IKioskSecurityService security,
    IKioskEnrolmentService enrolment,
    IDisplayIdentifyService identify,
    IKioskOfflineManifestService offline,
    AgentCaller caller,
    AgentKiosks kiosks)
{
    [McpServerTool(Name = "lanyard_kiosks_list", Title = "List kiosks", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kiosk PCs in your company: whether each is connected and healthy, what it runs, and what it's used for.")]
    public async Task<List<KioskSummary>> ListAsync()
    {
        IReadOnlyList<ClientConnectedWithCapabilitiesDTO> all = AgentCaller.Unwrap(await kioskList.GetClientsAsync());
        Dictionary<Guid, KioskHealthView> health = AgentCaller.Unwrap(await healthService.GetHealthAsync(
            [.. all.Select(x => new KioskHealthClient(x.Id, x.IsCurrentlyConnected, x.LastDisconnectDate))]));

        // The page still lists the kiosks when the releases can't be read.
        IReadOnlyDictionary<Guid, ClientUpdateTargetDTO>? targets = (await updatePolicy.GetTargetsAsync(all)).Data;

        return [.. all.OrderBy(x => x.Name).Select(x => new KioskSummary(
            x.Id, x.Name, x.LocationId, x.IsCurrentlyConnected,
            (health.GetValueOrDefault(x.Id)?.Status ?? KioskHealthStatus.NoTelemetry).ToString(), health.GetValueOrDefault(x.Id)?.Reasons ?? [],
            x.ReportedClientVersion, targets?.GetValueOrDefault(x.Id)?.TargetVersion, targets?.GetValueOrDefault(x.Id)?.Problem,
            x.ProjectionEnabled, x.DmxEnabled, x.ZoneScoreboardVersion == ZoneScoreboardVersion.Begeara2, x.VideoDeviceCount))];
    }

    [McpServerTool(Name = "lanyard_kiosks_get", Title = "Get a kiosk", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One kiosk's settings with the choices each one offers, its health, when it was paired, and its cameras. "
        + "Its screens are in lanyard_kiosk_screens_list and its gun names in lanyard_laser_guns_list.")]
    public async Task<KioskDetails> GetAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);

        KioskSettingsView view = AgentCaller.Unwrap(await settingsService.GetAsync(kioskId));
        KioskHealthView? health = AgentCaller.Unwrap(await healthService.GetClientHealthAsync(kioskId));
        KioskSecuritySummary signIn = AgentCaller.Unwrap(await security.GetAsync(kioskId));
        IEnumerable<ClientAvailableVideoDevice> cameras = AgentCaller.Unwrap(await clients.GetClientAvailableVideoDevicesAsync(kioskId));

        return new KioskDetails(Describe(kioskId, view), signIn.IsConnected, health is null ? null : Describe(health),
            [.. signIn.History.Select(x => new KioskSignInEntry(
                x.Source.ToString(), AgentKiosks.Local(x.CreatedUtc), AgentKiosks.Local(x.LastUsedUtc), x.IsActive, AgentKiosks.Local(x.RevokedUtc), x.RevokeReason))],
            [.. cameras.Select(x => x.DeviceName)]);
    }

    [McpServerTool(Name = "lanyard_kiosks_update", Title = "Change a kiosk's settings", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a kiosk's settings. Only what you pass is changed. For ids and choices, see lanyard_kiosks_get. "
        + "If anything is out of range nothing is saved. The answer says what couldn't be saved and what waits for a restart or reconnect.")]
    public async Task<KioskUpdateResult> UpdateAsync(
        Guid kioskId,
        string? name = null,
        [Description("From the kiosk's own list of locations. 0 for no location.")] int? locationId = null,
        [Description("The party room its screen is in. An empty string clears it.")] string? partyRoom = null,
        [Description("Restart the PC on a schedule.")] bool? autoRestart = null,
        [Description("How many units between restarts, 1 to 365.")] int? restartEvery = null,
        [Description("Day, Week or Month")] string? restartUnit = null,
        [Description("HH:mm")] string? restartTime = null,
        [Description("Test the kiosk every night. Failures raise an alert. See lanyard_kiosks_self_test_history for the results.")] bool? nightlyTest = null,
        [Description("Test 5 minutes after the scheduled restart. Without a scheduled restart, or when false, it tests at nightlyTestTime.")] bool? nightlyTestAfterRestart = null,
        [Description("HH:mm")] string? nightlyTestTime = null,
        [Description("What it tests: any of Speakers, Lights, LaserTag, Shows, Screens, Camera, Beep and Flash. Beep needs Speakers and Flash needs Lights. Replaces the whole list.")] List<string>? nightlyTestParts = null,
        [Description("Keep playing its shows when it loses the server.")] bool? offlineOn = null,
        int? offlineAfterSeconds = null,
        int? offlineCacheMb = null,
        int? musicCacheMb = null,
        [Description("An empty string uses the PC's default output.")] string? audioDeviceId = null,
        [Description("-12 to 12. Changes how music sounds straight away.")] int? bassDb = null,
        [Description("-12 to 12")] int? midDb = null,
        [Description("-12 to 12")] int? trebleDb = null,
        [Description("An empty string uses none.")] string? dmxDeviceId = null,
        [Description("Staff sign in on the kiosk's own screen. Needs a location and at least one screen.")] bool? staffSignIn = null,
        [Description("Staff can choose their name and type their clock-in PIN. This, signInWithQr or both.")] bool? signInWithPin = null,
        [Description("Staff can scan a QR code on the kiosk with their phone.")] bool? signInWithQr = null,
        [Description("Signs somebody out after this many minutes without use: 1, 2, 5, 10, 15 or 30.")] int? signOutAfterMinutes = null,
        [Description("What screens show before sign-in. Screens you leave out keep theirs.")] List<KioskScreenBeforeSignIn>? screensBeforeSignIn = null,
        [Description("The address the laser tag control box sends scores from.")] string? laserBoxIp = null,
        [Description("The address it sends them to. An empty string clears it.")] string? laserSendsToIp = null,
        [Description("An empty string lets the kiosk choose.")] string? laserNetworkCardId = null,
        bool? laserCaptureFilter = null,
        bool? laserPromiscuous = null,
        [Description("Stable, Canary or Pinned. Pinned needs pinnedVersion.")] string? updateRing = null,
        string? pinnedVersion = null)
    {
        await kiosks.RequireAsync(kioskId);

        KioskSettingsView view = AgentCaller.Unwrap(await settingsService.GetAsync(kioskId));
        KioskSettingsValues saved = view.Values;

        CheckReadable(view.AudioProblem, audioDeviceId);
        CheckReadable(view.LightingProblem, dmxDeviceId);
        CheckReadable(view.LaserProblem, laserBoxIp, laserSendsToIp, laserNetworkCardId, laserCaptureFilter, laserPromiscuous);
        CheckReadable(view.SignInProblem, staffSignIn, signInWithPin, signInWithQr, signOutAfterMinutes, screensBeforeSignIn);
        CheckReadable(view.UpdatesProblem, updateRing, pinnedVersion);

        KioskSettingsValues wanted = saved with
        {
            Name = name?.Trim() ?? saved.Name,
            LocationId = locationId is null ? saved.LocationId : locationId == 0 ? null : int.Parse(Choice(view.Locations, $"{locationId}", nameof(locationId))),
            PartyRoom = partyRoom is null ? saved.PartyRoom : string.IsNullOrWhiteSpace(partyRoom) ? null : partyRoom.Trim(),
            AutoRestart = autoRestart ?? saved.AutoRestart,
            RestartEvery = restartEvery?.ToString() ?? saved.RestartEvery,
            RestartUnit = restartUnit is null ? saved.RestartUnit : AgentCaller.ParseEnum<RestartIntervalUnit>(restartUnit, nameof(restartUnit)),
            RestartTime = restartTime is null ? saved.RestartTime : AgentCaller.ParseTime(restartTime, nameof(restartTime)),
            NightlyTest = nightlyTest ?? saved.NightlyTest,
            // A time on its own means that time, as on the page.
            NightlyTestAfterRestart = nightlyTestAfterRestart ?? (nightlyTestTime is null && saved.NightlyTestAfterRestart),
            NightlyTestTime = nightlyTestTime is null ? saved.NightlyTestTime : AgentCaller.ParseTime(nightlyTestTime, nameof(nightlyTestTime)),
            NightlyTestParts = nightlyTestParts is null ? saved.NightlyTestParts : AgentKiosks.SelfTestPartsOf(nightlyTestParts),
            OfflineEnabled = offlineOn ?? saved.OfflineEnabled,
            OfflineAfterSeconds = offlineAfterSeconds?.ToString() ?? saved.OfflineAfterSeconds,
            OfflineCacheMb = offlineCacheMb?.ToString() ?? saved.OfflineCacheMb,
            MusicCacheMb = musicCacheMb?.ToString() ?? saved.MusicCacheMb,
            AudioDeviceId = audioDeviceId is null ? saved.AudioDeviceId : audioDeviceId.Length == 0 ? null : Choice(view.AudioDevices, audioDeviceId, nameof(audioDeviceId)),
            Equaliser = new MusicEqualiserSettings(
                Db(bassDb, saved.Equaliser.BassDb, nameof(bassDb)), Db(midDb, saved.Equaliser.MidDb, nameof(midDb)), Db(trebleDb, saved.Equaliser.TrebleDb, nameof(trebleDb))),
            DmxDeviceId = dmxDeviceId is null ? saved.DmxDeviceId : dmxDeviceId.Length == 0 ? null : Guid.Parse(Choice(view.DmxDevices, dmxDeviceId, nameof(dmxDeviceId))),
            SignIn = staffSignIn ?? saved.SignIn,
            SignInWithPin = signInWithPin ?? saved.SignInWithPin,
            SignInWithQr = signInWithQr ?? saved.SignInWithQr,
            SignInIdleMinutes = signOutAfterMinutes ?? saved.SignInIdleMinutes,
            SignInScreens = (screensBeforeSignIn ?? []).Aggregate(saved.SignInScreens, (result, x) =>
                result.With(new KioskScreenSignIn(KnownScreen(view, x.Display), Mode(x.BeforeSignIn), x.HasTouchscreenOrMouse ?? result.Of(x.Display).HasInput))),
            LaserSourceIp = laserBoxIp?.Trim() ?? saved.LaserSourceIp,
            LaserDestinationIp = laserSendsToIp?.Trim() ?? saved.LaserDestinationIp,
            LaserNetworkCard = laserNetworkCardId is null ? saved.LaserNetworkCard
                : laserNetworkCardId.Length == 0 ? null : Choice(view.NetworkCards, laserNetworkCardId, nameof(laserNetworkCardId)),
            LaserCaptureFilter = laserCaptureFilter ?? saved.LaserCaptureFilter,
            LaserPromiscuous = laserPromiscuous ?? saved.LaserPromiscuous,
            UpdateRing = updateRing is null ? saved.UpdateRing : AgentCaller.ParseEnum<ClientUpdateRing>(updateRing, nameof(updateRing)),
            PinnedVersion = pinnedVersion ?? saved.PinnedVersion
        };

        // The page hides these boxes, and the save quietly ignores what's in a hidden one.
        if (!wanted.AutoRestart && (restartEvery is not null || restartUnit is not null || restartTime is not null))
        {
            throw new McpException("Scheduled restarts are off. Pass autoRestart true to set when they happen.");
        }

        if (restartEvery is not null && wanted.RestartUnit == RestartIntervalUnit.Month)
        {
            throw new McpException("Monthly restarts happen every month, so leave restartEvery out.");
        }

        if (!wanted.NightlyTest && (nightlyTestAfterRestart is not null || nightlyTestTime is not null || nightlyTestParts is not null))
        {
            throw new McpException("The nightly self-test is off. Pass nightlyTest true to change how it works.");
        }

        if (!wanted.OfflineEnabled && (offlineAfterSeconds is not null || offlineCacheMb is not null))
        {
            throw new McpException("Offline playing is off. Pass offlineOn true to change how it works.");
        }

        if (!wanted.SignIn && (signInWithPin is not null || signInWithQr is not null || signOutAfterMinutes is not null || screensBeforeSignIn is not null))
        {
            throw new McpException("Staff sign-in is off. Pass staffSignIn true to change how it works.");
        }

        if (wanted.UpdateRing != ClientUpdateRing.Pinned)
        {
            if (pinnedVersion is not null)
            {
                throw new McpException("Pass updateRing Pinned to hold the kiosk at a version.");
            }

            wanted = wanted with { PinnedVersion = updateRing is null ? saved.PinnedVersion : null };
        }

        return await SaveAsync(kioskId, view, wanted);
    }

    [McpServerTool(Name = "lanyard_kiosks_restart", Title = "Restart a kiosk", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Restarts the kiosk app, or the whole PC. In the venue its screens go blank and its music, lights and scores stop until it's back.")]
    public async Task<KioskMessage> RestartAsync(Guid kioskId, [Description("false restarts only the kiosk app.")] bool wholePc = false)
    {
        await kiosks.RequireAsync(kioskId);
        AgentCaller.Unwrap(await clients.RestartClientAsync(kioskId, wholePc ? ClientRestartType.Computer : ClientRestartType.Application));

        return new KioskMessage(kioskId, wholePc ? "The PC is restarting." : "The kiosk app is restarting.");
    }

    [McpServerTool(Name = "lanyard_kiosks_update_now", Title = "Update a kiosk now", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Makes a connected kiosk check for an update. If there is one it downloads it and restarts itself, which stops its screens, music and lights for a moment.")]
    public async Task<KioskMessage> UpdateNowAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);

        return new KioskMessage(kioskId, AgentCaller.Unwrap(await clients.RequestUpdateCheckAsync(kioskId))
            ? "It found an update and is downloading it. It restarts when it's ready."
            : "It's already on the version it should be.");
    }

    [McpServerTool(Name = "lanyard_kiosks_identify_screens", Title = "Show screen numbers", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Shows a large number on each of the kiosk's screens in the venue for a few seconds, over whatever is playing, to tell which is which.")]
    public async Task<IdentifyResult> IdentifyScreensAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);
        DisplayIdentifyView shown = AgentCaller.Unwrap(await identify.IdentifyAsync(kioskId));

        return new IdentifyResult(shown.DurationSeconds, [.. shown.Displays.Select(x => new IdentifiedScreen(
            x.Index, x.Number, x.DeviceName, x.Width, x.Height, x.IsPrimary, x.ProgramName, x.Shown, x.Error, x.Changed))]);
    }

    [McpServerTool(Name = "lanyard_kiosks_offline_content", Title = "What plays offline", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What the kiosk keeps playing if it loses the server, and the files it stores for that. Some scenes need the server and are left out.")]
    public async Task<OfflineContent> OfflineContentAsync(Guid kioskId, CancellationToken cancellationToken)
    {
        await kiosks.RequireAsync(kioskId);
        KioskOfflineManifestDTO manifest = AgentCaller.Unwrap(await offline.BuildManifestAsync(kioskId, cancellationToken));

        return new OfflineContent(manifest.OfflineFallbackEnabled, manifest.OfflineAfterSeconds, manifest.CacheLimitMb,
            [.. manifest.Displays.Select(x => new OfflineScreen(x.DisplayIndex, x.ProgramName, x.Scenes.Count, x.SkippedStepCount))],
            [.. manifest.Media.Select(x => new OfflineFile(x.FileName, Mb(x.SizeBytes)))],
            Mb(manifest.Media.Sum(x => x.SizeBytes)),
            [.. manifest.SignInScreens.Select(x => x.DisplayIndex)]);
    }

    [McpServerTool(Name = "lanyard_kiosks_find_pairing", Title = "Look up a pairing code", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kiosk waiting behind a pairing code. The person reads the code off the kiosk's screen; never guess one. Check the PC is the one they expect before pairing it.")]
    public async Task<PendingKiosk> FindPairingAsync(string code, CancellationToken cancellationToken)
    {
        PendingKioskEnrolment found = AgentCaller.Unwrap(await enrolment.FindPendingAsync(code, cancellationToken));

        return new PendingKiosk(found.MachineName, found.ReportedVersion, AgentKiosks.Local(found.CreatedUtc), AgentKiosks.Local(found.ExpiresUtc),
            found.ExistingName is not null, found.ExistingName, found.ExistingLocationId);
    }

    [McpServerTool(Name = "lanyard_kiosks_pair", Title = "Pair or turn down a kiosk", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Pairs the kiosk showing this code with your company, or turns it down. A paired kiosk can play your music and shows and run your lights. "
        + "Look the code up first with lanyard_kiosks_find_pairing.")]
    public async Task<KioskMessage> PairAsync(
        string code,
        [Description("true to pair it, false to turn it down")] bool approve,
        [Description("Leave out to keep an existing kiosk's name, or use the PC's own.")] string? name = null,
        [Description("Leave out to keep an existing kiosk's location. 0 for none.")] int? locationId = null,
        CancellationToken cancellationToken = default)
    {
        PendingKioskEnrolment found = AgentCaller.Unwrap(await enrolment.FindPendingAsync(code, cancellationToken));

        if (!approve)
        {
            AgentCaller.Unwrap(await enrolment.RejectAsync(code, cancellationToken));

            return new KioskMessage(found.ClientId, "Turned down. The kiosk says so on its screen.");
        }

        int? location = locationId switch
        {
            null => found.ExistingLocationId,
            0 => null,
            int id => await caller.ResolveLocationAsync(id)
        };

        Guid paired = AgentCaller.Unwrap(await enrolment.ApproveAsync(code, name ?? found.ExistingName ?? found.MachineName ?? string.Empty, location, cancellationToken));

        return new KioskMessage(paired, "Paired. It connects in a few seconds.");
    }

    [McpServerTool(Name = "lanyard_kiosks_renew_credential", Title = "Renew a kiosk's credential", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Gives a connected kiosk a new sign-in credential and retires the old one. It reconnects at once. You never see the credential.")]
    public async Task<KioskMessage> RenewCredentialAsync(Guid kioskId)
    {
        await kiosks.RequireAsync(kioskId);
        AgentCaller.Unwrap(await security.RotateAsync(kioskId));

        return new KioskMessage(kioskId, "It has a new credential.");
    }

    [McpServerTool(Name = "lanyard_kiosks_revoke", Title = "Cut off a kiosk", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Cuts a kiosk off straight away, for example if the PC was stolen. It can't reconnect until someone at the kiosk pairs it again. Its settings are kept.")]
    public async Task<KioskMessage> RevokeAsync(Guid kioskId, string? reason = null)
    {
        await kiosks.RequireAsync(kioskId);
        AgentCaller.Unwrap(await security.RevokeAsync(kioskId, reason?.Trim() is { Length: > 200 } text ? text[..200] : reason));

        return new KioskMessage(kioskId, "Cut off. It has to be paired again.");
    }

    private async Task<KioskUpdateResult> SaveAsync(Guid kioskId, KioskSettingsView view, KioskSettingsValues wanted)
    {
        KioskSettingsSaveResult result = await settingsService.SaveAsync(kioskId, view, view.Values, wanted);

        if (result.FieldErrors.Count > 0)
        {
            throw new McpException("Nothing was saved. " + string.Join(" ", result.FieldErrors.Select(x => $"{Parameter(x.Key)}: {x.Value}")));
        }

        return new KioskUpdateResult(result.Problems, result.Notes, Describe(kioskId, AgentCaller.Unwrap(await settingsService.GetAsync(kioskId))));
    }

    private static string Parameter(string field) => field switch
    {
        nameof(KioskSettingsValues.LaserSourceIp) => "laserBoxIp",
        nameof(KioskSettingsValues.LaserDestinationIp) => "laserSendsToIp",
        nameof(KioskSettingsValues.SignIn) => "staffSignIn",
        nameof(KioskSettingsValues.SignInIdleMinutes) => "signOutAfterMinutes",
        nameof(KioskSettingsValues.SignInScreens) => "screensBeforeSignIn",
        _ => JsonNamingPolicy.CamelCase.ConvertName(field)
    };

    // The page greys out a section it couldn't read, as its boxes hold defaults, not what's saved.
    private static void CheckReadable(string? problem, params object?[] wanted)
    {
        if (problem is not null && wanted.Any(x => x is not null))
        {
            throw new McpException($"{problem} Nothing was saved.");
        }
    }

    private static string Choice(IReadOnlyList<KioskSettingsOption> options, string id, string name) =>
        options.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase))?.Id
            ?? throw new McpException($"{name} isn't one of this kiosk's choices. See lanyard_kiosks_get.");

    private static int KnownScreen(KioskSettingsView view, int display) =>
        view.Screens.Any(x => x.DisplayIndex == display) ? display
        : throw new McpException($"The kiosk has no show on display {display}. See lanyard_kiosk_screens_list.");

    private static KioskSignInMode Mode(string beforeSignIn) => beforeSignIn.Trim().ToLowerInvariant() switch
    {
        "none" => KioskSignInMode.Off,
        "hideeverything" => KioskSignInMode.HideEverything,
        "chosenwidgets" => KioskSignInMode.ChosenWidgets,
        _ => throw new McpException("beforeSignIn must be None, HideEverything or ChosenWidgets.")
    };

    private static int Db(int? wanted, int saved, string name) =>
        wanted is null ? saved
        : wanted is >= MusicEqualiserSettings.MinDb and <= MusicEqualiserSettings.MaxDb ? wanted.Value
        : throw new McpException($"{name} must be from {MusicEqualiserSettings.MinDb} to {MusicEqualiserSettings.MaxDb}.");

    private static double Mb(long bytes) => Math.Round(bytes / 1048576d, 1);

    private static KioskSettingsInfo Describe(Guid id, KioskSettingsView view)
    {
        KioskSettingsValues x = view.Values;

        return new KioskSettingsInfo(id, x.Name, x.LocationId, x.PartyRoom,
            new KioskRestartPlan(x.AutoRestart, x.RestartEvery, x.RestartUnit.ToString(), x.RestartTime?.ToString("HH:mm")),
            new KioskNightlyTest(x.NightlyTest, x.AutoRestart && x.NightlyTestAfterRestart, x.NightlyTestTime?.ToString("HH:mm"), AgentKiosks.Names(x.NightlyTestParts) ?? []),
            new KioskOffline(x.OfflineEnabled, x.OfflineAfterSeconds, x.OfflineCacheMb), x.MusicCacheMb, x.AudioDeviceId,
            new KioskEqualiser(x.Equaliser.BassDb, x.Equaliser.MidDb, x.Equaliser.TrebleDb), x.DmxDeviceId?.ToString(),
            new KioskStaffSignIn(x.SignIn, x.SignInWithPin, x.SignInWithQr, x.SignInIdleMinutes,
                [.. view.Screens.Select(s => new KioskScreenBeforeSignIn(s.DisplayIndex, x.SignInScreens.ModeOf(s.DisplayIndex) is KioskSignInMode mode and not KioskSignInMode.Off ? mode.ToString() : "None",
                    x.SignInScreens.Of(s.DisplayIndex).HasInput))]),
            new KioskLaser(x.LaserSourceIp, x.LaserDestinationIp, x.LaserNetworkCard, x.LaserCaptureFilter, x.LaserPromiscuous),
            new KioskUpdates(x.UpdateRing.ToString(), x.PinnedVersion, view.ReportedVersion, view.UpdateTarget?.TargetVersion, view.UpdateTarget?.Problem),
            Choices(view.Locations), Choices(view.AudioDevices), Choices(view.DmxDevices), Choices(view.NetworkCards),
            [.. view.Releases.Select(r => r.Version)],
            [.. new[] { view.AudioProblem, view.LaserProblem, view.GunNamesProblem, view.LightingProblem, view.SignInProblem, view.UpdatesProblem }.OfType<string>()]);
    }

    private static List<KioskChoice> Choices(IReadOnlyList<KioskSettingsOption> options) => [.. options.Select(x => new KioskChoice(x.Id, x.Name, x.IsMissing))];

    private static KioskHealthInfo Describe(KioskHealthView x) => new(
        x.Status.ToString(), x.Reasons, AgentKiosks.Local(x.Snapshot?.LastHeartbeatUtc), AgentKiosks.Local(x.Snapshot?.ProcessStartedUtc),
        x.Snapshot?.CpuPercent, x.Snapshot?.MemoryPercent, x.Snapshot?.SystemDriveFreeBytes is long free ? Math.Round(free / 1073741824d, 1) : null,
        x.Snapshot is { DmxConfigured: true } ? x.Snapshot.DmxOpen : null, x.Snapshot?.PreferredAudioDevicePresent,
        x.Snapshot is { PacketCaptureConfigured: true } ? x.Snapshot.PacketCaptureRunning : null, x.Snapshot?.ProjectionRunningCount,
        x.Snapshot?.OfflineFallbackReady, x.Snapshot?.OfflineVideosNotCached, AgentKiosks.Local(x.Snapshot?.LastOfflineStartedUtc), AgentKiosks.Local(x.Snapshot?.LastOfflineEndedUtc));
}
