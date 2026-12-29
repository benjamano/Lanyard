using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Audio;
using Lanyard.Shared.Enum;
using System.Reflection;

namespace Lanyard.Infrastructure.DTO.Clients;

/// <summary>
/// What the boxes on a kiosk's settings page hold. A value, so two of them can be compared to tell
/// whether anything is unsaved. Number boxes are kept as typed, to say what's wrong with them.
/// </summary>
public sealed record KioskSettingsValues
{
    public string Name { get; init; } = string.Empty;
    public int? LocationId { get; init; }
    public string? PartyRoom { get; init; }

    public bool AutoRestart { get; init; }
    public string RestartEvery { get; init; } = "1";
    public RestartIntervalUnit RestartUnit { get; init; } = RestartIntervalUnit.Day;

    /// <summary>Null while the box is empty.</summary>
    public TimeOnly? RestartTime { get; init; } = new(4, 0);

    public bool NightlyTest { get; init; }
    public bool NightlyTestAfterRestart { get; init; } = true;

    /// <summary>Null while the box is empty.</summary>
    public TimeOnly? NightlyTestTime { get; init; } = new(4, 30);
    public SelfTestParts NightlyTestParts { get; init; }

    public bool OfflineEnabled { get; init; }
    public string OfflineAfterSeconds { get; init; } = string.Empty;
    public string OfflineCacheMb { get; init; } = string.Empty;

    public string MusicCacheMb { get; init; } = string.Empty;
    public string? AudioDeviceId { get; init; }
    public MusicEqualiserSettings Equaliser { get; init; } = MusicEqualiserSettings.Flat;

    public Guid? DmxDeviceId { get; init; }

    public bool SignIn { get; init; }
    public bool SignInWithPin { get; init; } = true;
    public bool SignInWithQr { get; init; }
    public int SignInIdleMinutes { get; init; } = 2;
    public KioskScreenSignIns SignInScreens { get; init; } = KioskScreenSignIns.None;

    public string LaserSourceIp { get; init; } = string.Empty;
    public string LaserDestinationIp { get; init; } = string.Empty;
    public string? LaserNetworkCard { get; init; }
    public bool LaserCaptureFilter { get; init; }
    public bool LaserPromiscuous { get; init; } = true;

    /// <summary>Kept for the kiosk's location, not the kiosk.</summary>
    public GunNameSheet GunNames { get; init; } = GunNameSheet.None;

    public ClientUpdateRing UpdateRing { get; init; } = ClientUpdateRing.Stable;
    public string? PinnedVersion { get; init; }

    private static readonly PropertyInfo[] Boxes = typeof(KioskSettingsValues).GetProperties(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>
    /// What was read again, with the boxes that differ from <paramref name="saved"/> kept as they are here.
    /// </summary>
    public KioskSettingsValues Over(KioskSettingsValues saved, KioskSettingsValues read)
    {
        KioskSettingsValues result = read with { };

        foreach (PropertyInfo box in Boxes)
        {
            object? here = box.GetValue(this);

            if (!Equals(here, box.GetValue(saved)))
            {
                box.SetValue(result, here);
            }
        }

        // One box each to this, but on the page each gun and each screen is its own.
        return result with
        {
            GunNames = GunNames.Over(saved.GunNames, read.GunNames),
            SignInScreens = SignInScreens.Over(saved.SignInScreens, read.SignInScreens)
        };
    }
}

/// <param name="AfterRestart">After the scheduled restart, when there is one. Otherwise at <paramref name="Time"/>.</param>
/// <param name="Time">In the venue's time.</param>
public sealed record KioskNightlyTestChoices(bool Enabled, bool AfterRestart, TimeOnly Time, SelfTestParts Parts);

public sealed record KioskSettingsOption(string Id, string Name, bool IsMissing = false);

/// <summary>One of the kiosk's screens that has a show, and the show's name.</summary>
public sealed record KioskSettingsScreen(int DisplayIndex, string Show);

/// <summary>A kiosk's saved settings and the choices its boxes offer.</summary>
public sealed record KioskSettingsView
{
    public required KioskSettingsValues Values { get; init; }
    public string? ReportedVersion { get; init; }
    public DateTime? VersionReportedAt { get; init; }

    public IReadOnlyList<KioskSettingsOption> Locations { get; init; } = [];
    public IReadOnlyList<KioskSettingsOption> AudioDevices { get; init; } = [];
    public IReadOnlyList<KioskSettingsOption> DmxDevices { get; init; } = [];
    public IReadOnlyList<KioskSettingsOption> NetworkCards { get; init; } = [];
    public IReadOnlyList<KioskSettingsScreen> Screens { get; init; } = [];
    public IReadOnlyList<ClientRelease> Releases { get; init; } = [];

    /// <summary>Null when the releases couldn't be read; the rest of the page still works.</summary>
    public ClientUpdateTargetDTO? UpdateTarget { get; init; }

    /// <summary>What couldn't be read, by section, in words for the page.</summary>
    public string? AudioProblem { get; init; }
    public string? LaserProblem { get; init; }
    public string? GunNamesProblem { get; init; }
    public string? LightingProblem { get; init; }
    public string? UpdatesProblem { get; init; }
    public string? SignInProblem { get; init; }
}

/// <param name="Saved">What is saved now: the wanted values, less any part that failed.</param>
/// <param name="FieldErrors">What's wrong with a box, by its property name. Nothing was saved if there are any.</param>
/// <param name="Problems">Parts that couldn't be saved.</param>
/// <param name="Notes">When a saved part takes effect, if that isn't now.</param>
public sealed record KioskSettingsSaveResult(
    KioskSettingsValues Saved,
    IReadOnlyDictionary<string, string> FieldErrors,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Notes,
    ClientUpdateTargetDTO? UpdateTarget);
