using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.ZoneScoreboard;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Audio;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.Enum;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Lanyard.Application.Services.Clients;

public class KioskSettingsService(
    IClientService clients,
    ICompanyLocationService locations,
    IClientZoneScoreboardService laser,
    IClientUpdatePolicyService updates,
    IClientReleaseCatalogService releases,
    IGunNameService gunNames,
    IKioskSessionService sessions,
    IKioskSelfTestService selfTests,
    ILogger<KioskSettingsService> logger) : IKioskSettingsService
{
    public const int MinMusicCacheMb = 50;
    public const int MaxRestartEvery = 365;

    private readonly IClientService _clients = clients;
    private readonly ICompanyLocationService _locations = locations;
    private readonly IClientZoneScoreboardService _laser = laser;
    private readonly IClientUpdatePolicyService _updates = updates;
    private readonly IClientReleaseCatalogService _releases = releases;
    private readonly IGunNameService _gunNames = gunNames;
    private readonly IKioskSessionService _sessions = sessions;
    private readonly IKioskSelfTestService _selfTests = selfTests;
    private readonly ILogger<KioskSettingsService> _logger = logger;

    public async Task<Result<KioskSettingsView>> GetAsync(Guid clientId)
    {
        try
        {
            Result<Client?> clientResult = await _clients.GetClientFromIdAsync(clientId);

            if (!clientResult.IsSuccess)
            {
                return Result<KioskSettingsView>.Fail(clientResult.Error ?? "The kiosk couldn't be read.");
            }

            if (clientResult.Data is not Client client)
            {
                return Result<KioskSettingsView>.Fail("That kiosk doesn't exist.");
            }

            Result<List<Location>> locationsResult = await _locations.GetLocationsAsync(client.CompanyId);

            if (!locationsResult.IsSuccess)
            {
                return Result<KioskSettingsView>.Fail(locationsResult.Error ?? "The locations couldn't be read.");
            }

            Result<IEnumerable<ClientAvailableAudioDevice>> audio = await _clients.GetClientAvailableAudioDevicesAsync(clientId);
            Result<IEnumerable<ClientAvailableDmxDevice>> dmx = await _clients.GetClientAvailableDmxDevicesAsync(clientId);
            Result<ZoneScoreboardSettings?> laserSettings = await _laser.GetZoneScoreboardSettingsAsync(clientId);
            Result<List<ClientAvailableNetworkInterface>> networkCards = await _laser.GetClientAvailableNetworkInterfacesAsync(clientId);
            Result<ClientUpdateTargetDTO> target = await _updates.GetTargetAsync(clientId);
            Result<IReadOnlyList<ClientRelease>> releaseList = await _releases.GetReleasesAsync();

            Result<IEnumerable<ClientProjectionSettings>> screens = await _clients.GetClientProjectionSettingsAsync(clientId);
            List<ClientProjectionSettings> screenRows = [.. (screens.Data ?? []).OrderBy(x => x.DisplayIndex)];

            Result<GunNameSheet> gunNames = await _gunNames.GetForKioskAsync(clientId);

            ZoneScoreboardSettings? savedLaser = laserSettings.Data;
            List<ClientAvailableDmxDevice> dmxDevices = [.. dmx.Data ?? []];

            KioskSettingsValues values = new()
            {
                Name = client.Name,
                LocationId = client.LocationId,
                PartyRoom = client.PartyRoom,
                AutoRestart = client.AutoRestartEnabled,
                RestartEvery = client.AutoRestartIntervalCount.ToString(),
                RestartUnit = client.AutoRestartIntervalUnit,
                RestartTime = client.AutoRestartTimeOfDay,
                NightlyTest = client.NightlyTestEnabled,
                NightlyTestAfterRestart = client.NightlyTestAfterRestart,
                NightlyTestTime = client.NightlyTestTime,
                NightlyTestParts = client.NightlyTestParts,
                OfflineEnabled = client.OfflineFallbackEnabled,
                OfflineAfterSeconds = client.OfflineAfterSeconds.ToString(),
                OfflineCacheMb = client.ProjectionCacheLimitMb.ToString(),
                MusicCacheMb = client.MusicCacheLimitMb.ToString(),
                AudioDeviceId = string.IsNullOrEmpty(client.PreferredAudioDeviceId) ? null : client.PreferredAudioDeviceId,
                Equaliser = new MusicEqualiserSettings(client.EqBassDb, client.EqMidDb, client.EqTrebleDb),
                DmxDeviceId = dmxDevices.FirstOrDefault(x => x.IsPrimaryDevice)?.Id,
                SignIn = client.SignInEnabled,
                SignInWithPin = client.SignInWithPin,
                SignInWithQr = client.SignInWithQr,
                SignInIdleMinutes = client.SignInIdleMinutes,
                SignInScreens = screenRows.Aggregate(KioskScreenSignIns.None, (result, x) => result.With(new KioskScreenSignIn(x.DisplayIndex, x.SignInMode, x.HasInput))),
                LaserSourceIp = savedLaser?.SourceIp ?? string.Empty,
                LaserDestinationIp = savedLaser?.DestinationIp ?? string.Empty,
                LaserNetworkCard = string.IsNullOrEmpty(savedLaser?.PreferredDeviceMacAddress) ? null : savedLaser.PreferredDeviceMacAddress,
                LaserCaptureFilter = savedLaser?.UseCaptureFilter ?? false,
                LaserPromiscuous = savedLaser?.PromiscuousCapture ?? true,
                GunNames = gunNames.Data ?? GunNameSheet.None,
                UpdateRing = client.UpdateRing,
                PinnedVersion = client.UpdateRing == ClientUpdateRing.Pinned ? client.PinnedClientVersion : null
            };

            return Result<KioskSettingsView>.Ok(new KioskSettingsView
            {
                Values = values,
                ReportedVersion = client.ReportedClientVersion,
                VersionReportedAt = client.ClientVersionReportedAt,
                // A closed location stays listed for the kiosk that is still set to it, so the box
                // doesn't show a different one.
                Locations = [.. locationsResult.Data!
                    .Where(x => x.IsActive || x.Id == client.LocationId)
                    .OrderBy(x => x.Name)
                    .Select(x => new KioskSettingsOption(x.Id.ToString(), x.IsActive ? x.Name : $"{x.Name} (closed)", !x.IsActive))],
                AudioDevices = WithSaved(
                    (audio.Data ?? []).Select(x => new KioskSettingsOption(x.DeviceId, x.DeviceName)),
                    values.AudioDeviceId, client.PreferredAudioDeviceName ?? "Unknown device"),
                DmxDevices = [.. dmxDevices.Select(x => new KioskSettingsOption(x.Id.ToString(), x.Name))],
                NetworkCards = WithSaved(
                    (networkCards.Data ?? []).Select(x => new KioskSettingsOption(x.MacAddress.ToString(), x.Name)),
                    values.LaserNetworkCard, values.LaserNetworkCard ?? string.Empty),
                Screens = [.. screenRows.DistinctBy(x => x.DisplayIndex).Select(x => new KioskSettingsScreen(x.DisplayIndex, x.ProjectionProgram?.Name ?? string.Empty))],
                Releases = [.. (releaseList.Data ?? []).Where(x => x.WithdrawnAt == null)],
                UpdateTarget = target.IsSuccess && releaseList.IsSuccess ? target.Data : null,
                AudioProblem = audio.IsSuccess ? null : audio.Error,
                LightingProblem = dmx.IsSuccess ? null : dmx.Error,
                LaserProblem = !laserSettings.IsSuccess ? laserSettings.Error : networkCards.IsSuccess ? null : networkCards.Error,
                SignInProblem = screens.IsSuccess ? null : screens.Error,
                GunNamesProblem = gunNames.IsSuccess ? null : gunNames.Error,
                UpdatesProblem = !target.IsSuccess ? target.Error : releaseList.IsSuccess ? null : releaseList.Error
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading the settings of client {ClientId}", clientId);
            return Result<KioskSettingsView>.Fail(ex.Message);
        }
    }

    public async Task<KioskSettingsSaveResult> SaveAsync(Guid clientId, KioskSettingsView view, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        wanted = WithoutHidden(saved, wanted);

        KioskSettingsValues now = saved;
        ClientUpdateTargetDTO? target = view.UpdateTarget;
        List<string> problems = [];
        List<string> notes = [];

        Dictionary<string, string> fieldErrors = Validate(view, saved, wanted);

        if (fieldErrors.Count > 0)
        {
            return new KioskSettingsSaveResult(saved, fieldErrors, problems, notes, target);
        }

        // Each part on its own, so one that fails doesn't stop the rest.
        async Task PartAsync(string what, KioskSettingsValues after, Func<Task<string?>> save)
        {
            if (after == now)
            {
                return;
            }

            string? error;

            try
            {
                error = await save();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error saving {Part} of client {ClientId}", what, clientId);
                error = ex.Message;
            }

            if (error is null)
            {
                now = after;
            }
            else
            {
                problems.Add($"{what}: {error.TrimEnd('.')}.");
            }
        }

        // Before the location, as they are the names of the guns where the kiosk is now.
        await PartAsync("Gun names", now with { GunNames = wanted.GunNames },
            async () => ErrorOf(await _gunNames.SaveAsync(clientId, saved.GunNames, wanted.GunNames)));

        await PartAsync("Location", now with { LocationId = wanted.LocationId },
            async () =>
            {
                string? error = ErrorOf(await _clients.SetClientLocationAsync(clientId, wanted.LocationId));

                if (error is null)
                {
                    _gunNames.KioskMoved();
                }

                return error;
            });

        await PartAsync("Party room", now with { PartyRoom = wanted.PartyRoom },
            async () => ErrorOf(await _clients.SetClientPartyRoomAsync(clientId, wanted.PartyRoom)));

        KioskSettingsValues row = now with
        {
            Name = wanted.Name,
            AutoRestart = wanted.AutoRestart,
            RestartEvery = wanted.RestartEvery,
            RestartUnit = wanted.RestartUnit,
            RestartTime = wanted.RestartTime,
            MusicCacheMb = wanted.MusicCacheMb
        };

        bool needsRestart = (row with { Name = now.Name }) != now;

        await PartAsync(RowPart(now, wanted), row, async () => await SaveRowAsync(clientId, saved, wanted));

        if (needsRestart && now == row)
        {
            notes.Add(saved.MusicCacheMb == wanted.MusicCacheMb
                ? "The restart schedule applies when the kiosk next restarts."
                : "Some changes apply when the kiosk next restarts.");
        }

        await PartAsync("Nightly self-test", now with
        {
            NightlyTest = wanted.NightlyTest,
            NightlyTestAfterRestart = wanted.NightlyTestAfterRestart,
            NightlyTestTime = wanted.NightlyTestTime,
            NightlyTestParts = wanted.NightlyTestParts
        },
            async () => await SaveNightlyTestAsync(clientId, saved, wanted));

        await PartAsync("Sign-in", now with
        {
            SignIn = wanted.SignIn,
            SignInWithPin = wanted.SignInWithPin,
            SignInWithQr = wanted.SignInWithQr,
            SignInIdleMinutes = wanted.SignInIdleMinutes,
            SignInScreens = wanted.SignInScreens
        },
            async () => await SaveSignInAsync(clientId, saved, wanted));

        // What an open kiosk page shows of these, and whether somebody may stay signed in on it.
        if ((now.Name, now.LocationId, SignInOf(now)) != (saved.Name, saved.LocationId, SignInOf(saved)))
        {
            await _sessions.SettingsChangedAsync(clientId);
        }

        await PartAsync("Audio output", now with { AudioDeviceId = wanted.AudioDeviceId }, async () =>
        {
            string? name = view.AudioDevices.FirstOrDefault(x => x.Id == wanted.AudioDeviceId)?.Name;
            Result<bool> result = await _clients.SetClientPreferredAudioDeviceAsync(clientId, wanted.AudioDeviceId, name);

            if (result is { IsSuccess: true, Data: false })
            {
                notes.Add("The audio output applies when the kiosk next connects.");
            }

            return ErrorOf(result);
        });

        await PartAsync("Equaliser", now with { Equaliser = wanted.Equaliser }, async () =>
        {
            Result<ClientEqualiserStateDTO> result = await _clients.SetClientEqualiserAsync(clientId, wanted.Equaliser);

            if (result.IsSuccess && result.Data!.Status != EqualiserApplyStatus.Applied)
            {
                notes.Add(result.Data.Status == EqualiserApplyStatus.SavedKioskOffline
                    ? "The equaliser applies when the kiosk next connects."
                    : "The equaliser applies once the kiosk updates.");
            }

            return ErrorOf(result);
        });

        await PartAsync("Offline", now with
        {
            OfflineEnabled = wanted.OfflineEnabled,
            OfflineAfterSeconds = wanted.OfflineAfterSeconds,
            OfflineCacheMb = wanted.OfflineCacheMb
        }, async () => await SaveOfflineAsync(clientId, saved, wanted));

        await PartAsync("Lighting", now with { DmxDeviceId = wanted.DmxDeviceId }, async () =>
        {
            string? error = await SaveLightingAsync(clientId, saved, wanted);

            // The kiosk is only told which one to use when it connects.
            if (error is null)
            {
                notes.Add("The DMX device applies when the kiosk next connects.");
            }

            return error;
        });

        await PartAsync("Laser tag", now with
        {
            LaserSourceIp = wanted.LaserSourceIp,
            LaserDestinationIp = wanted.LaserDestinationIp,
            LaserNetworkCard = wanted.LaserNetworkCard,
            LaserCaptureFilter = wanted.LaserCaptureFilter,
            LaserPromiscuous = wanted.LaserPromiscuous
        }, async () => await SaveLaserAsync(clientId, saved, wanted));

        await PartAsync("Updates", now with { UpdateRing = wanted.UpdateRing, PinnedVersion = wanted.PinnedVersion }, async () =>
        {
            Result<ClientUpdateTargetDTO> result = await _updates.SetUpdateRingAsync(clientId, wanted.UpdateRing, wanted.PinnedVersion);

            if (result.IsSuccess)
            {
                target = result.Data;

                if (target!.IsOffTarget)
                {
                    notes.Add($"The kiosk moves to v{target.TargetVersion} when it next restarts.");
                }
            }

            return ErrorOf(result);
        });

        return new KioskSettingsSaveResult(now, fieldErrors, problems, notes, target);
    }

    // A box that is hidden, because its switch is off, keeps what was saved: anything wrong in it
    // couldn't be seen, and would stop the save without saying why.
    private static KioskSettingsValues WithoutHidden(KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        if (!wanted.AutoRestart)
        {
            wanted = wanted with { RestartEvery = saved.RestartEvery, RestartUnit = saved.RestartUnit, RestartTime = saved.RestartTime };
        }
        else if (wanted.RestartUnit == RestartIntervalUnit.Month)
        {
            wanted = wanted with { RestartEvery = saved.RestartEvery };
        }

        if (!wanted.NightlyTest)
        {
            wanted = wanted with
            {
                NightlyTestAfterRestart = saved.NightlyTestAfterRestart,
                NightlyTestTime = saved.NightlyTestTime,
                NightlyTestParts = saved.NightlyTestParts
            };
        }
        else if (wanted.AutoRestart && wanted.NightlyTestAfterRestart)
        {
            wanted = wanted with { NightlyTestTime = wanted.NightlyTestTime ?? saved.NightlyTestTime };
        }

        if (!wanted.OfflineEnabled)
        {
            wanted = wanted with { OfflineAfterSeconds = saved.OfflineAfterSeconds, OfflineCacheMb = saved.OfflineCacheMb };
        }

        if (!wanted.SignIn)
        {
            wanted = wanted with
            {
                SignInWithPin = saved.SignInWithPin,
                SignInWithQr = saved.SignInWithQr,
                SignInIdleMinutes = saved.SignInIdleMinutes,
                SignInScreens = saved.SignInScreens
            };
        }

        return wanted;
    }

    private static (bool, bool, bool, int, KioskScreenSignIns) SignInOf(KioskSettingsValues x) =>
        (x.SignIn, x.SignInWithPin, x.SignInWithQr, x.SignInIdleMinutes, x.SignInScreens);

    // Only what changed is checked: an old kiosk can hold a limit from before the current minimum,
    // which shouldn't stop someone renaming it.
    private static Dictionary<string, string> Validate(KioskSettingsView view, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Dictionary<string, string> errors = [];

        if (string.IsNullOrWhiteSpace(wanted.Name))
        {
            errors[nameof(KioskSettingsValues.Name)] = "Enter a name.";
        }

        if (wanted.RestartEvery != saved.RestartEvery && !InRange(wanted.RestartEvery, 1, MaxRestartEvery))
        {
            errors[nameof(KioskSettingsValues.RestartEvery)] = $"Enter 1 to {MaxRestartEvery}.";
        }

        if (wanted.RestartTime is null)
        {
            errors[nameof(KioskSettingsValues.RestartTime)] = "Enter a time.";
        }

        if (wanted.OfflineEnabled && (wanted.OfflineEnabled, wanted.OfflineAfterSeconds, wanted.OfflineCacheMb) != (saved.OfflineEnabled, saved.OfflineAfterSeconds, saved.OfflineCacheMb))
        {
            if (!InRange(wanted.OfflineAfterSeconds, KioskOfflineLimits.MinOfflineAfterSeconds, KioskOfflineLimits.MaxOfflineAfterSeconds))
            {
                errors[nameof(KioskSettingsValues.OfflineAfterSeconds)] =
                    $"Enter {KioskOfflineLimits.MinOfflineAfterSeconds} to {KioskOfflineLimits.MaxOfflineAfterSeconds} seconds.";
            }

            if (!InRange(wanted.OfflineCacheMb, KioskOfflineLimits.MinCacheLimitMb, int.MaxValue))
            {
                errors[nameof(KioskSettingsValues.OfflineCacheMb)] = $"Enter {KioskOfflineLimits.MinCacheLimitMb} MB or more.";
            }
        }

        if (wanted.NightlyTest)
        {
            if (wanted.NightlyTestParts == SelfTestParts.None)
            {
                errors[nameof(KioskSettingsValues.NightlyTestParts)] = KioskSelfTestService.NothingPicked;
            }

            if (wanted.NightlyTestTime is null)
            {
                errors[nameof(KioskSettingsValues.NightlyTestTime)] = "Enter a time.";
            }
        }

        // Moving a kiosk out of its location counts: nobody could sign in on it any more.
        if (wanted.SignIn && (wanted.LocationId, SignInOf(wanted)) != (saved.LocationId, SignInOf(saved)))
        {
            if (wanted.LocationId is null)
            {
                errors[nameof(KioskSettingsValues.SignIn)] = "Choose this kiosk's location first.";
            }

            if (!view.Screens.Any(x => wanted.SignInScreens.ModeOf(x.DisplayIndex) != KioskSignInMode.Off))
            {
                errors[nameof(KioskSettingsValues.SignInScreens)] = "Choose at least one screen.";
            }

            if (!wanted.SignInWithPin && !wanted.SignInWithQr)
            {
                errors[nameof(KioskSettingsValues.SignInWithPin)] = "Choose Name and PIN, QR code or both.";
            }
            else if (!wanted.SignInWithQr && wanted.SignInScreens.NeedsQr)
            {
                errors[nameof(KioskSettingsValues.SignInWithQr)] = "Turn on QR code. A screen with no touchscreen or mouse needs it.";
            }

            if (!KioskSignInScreen.IdleChoices.Contains(wanted.SignInIdleMinutes))
            {
                errors[nameof(KioskSettingsValues.SignInIdleMinutes)] = $"Choose {string.Join(", ", KioskSignInScreen.IdleChoices)} minutes.";
            }
        }

        if (wanted.MusicCacheMb != saved.MusicCacheMb && !InRange(wanted.MusicCacheMb, MinMusicCacheMb, int.MaxValue))
        {
            errors[nameof(KioskSettingsValues.MusicCacheMb)] = $"Enter {MinMusicCacheMb} MB or more.";
        }

        if (!Laser(wanted).Equals(Laser(saved)))
        {
            // Without the address the scores are sent from, the kiosk reads no games.
            if (!IsAddress(wanted.LaserSourceIp))
            {
                errors[nameof(KioskSettingsValues.LaserSourceIp)] = "Enter an IP address, like 192.168.0.10.";
            }

            if (wanted.LaserDestinationIp.Length > 0 && !IsAddress(wanted.LaserDestinationIp))
            {
                errors[nameof(KioskSettingsValues.LaserDestinationIp)] = "Enter an IP address, like 192.168.0.255.";
            }
        }

        // The page says which guns and why, from the same rules.
        if (wanted.GunNames != saved.GunNames && GunNameRules.Problems(wanted.GunNames.Guns).Count > 0)
        {
            errors[nameof(KioskSettingsValues.GunNames)] = "Check the gun names.";
        }

        if (wanted.UpdateRing == ClientUpdateRing.Pinned
            && (wanted.UpdateRing, wanted.PinnedVersion) != (saved.UpdateRing, saved.PinnedVersion)
            && !view.Releases.Any(x => x.Version == wanted.PinnedVersion))
        {
            errors[nameof(KioskSettingsValues.PinnedVersion)] = "Choose a version.";
        }

        return errors;
    }

    private static object Laser(KioskSettingsValues x) =>
        (x.LaserSourceIp, x.LaserDestinationIp, x.LaserNetworkCard, x.LaserCaptureFilter, x.LaserPromiscuous);

    // Checked against what the kiosk has now: the page may have been open a while, and choosing a
    // device that has gone would leave the kiosk with none.
    private async Task<string?> SaveLightingAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        if (wanted.DmxDeviceId is not Guid device)
        {
            return ErrorOf(await _clients.RemoveClientPrimaryDevice(clientId, saved.DmxDeviceId!.Value));
        }

        Result<IEnumerable<ClientAvailableDmxDevice>> devices = await _clients.GetClientAvailableDmxDevicesAsync(clientId);

        if (!devices.IsSuccess)
        {
            return ErrorOf(devices);
        }

        return devices.Data!.Any(x => x.Id == device)
            ? ErrorOf(await _clients.SetClientPrimaryDmxDeviceAsync(clientId, device))
            : "that DMX device isn't connected any more";
    }

    // Onto a fresh copy of the row, and only what was changed here: writing back the one read when
    // the page opened would restore the connection ID the kiosk had then.
    private async Task<string?> SaveRowAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Result<Client?> fresh = await _clients.GetClientFromIdAsync(clientId);

        if (!fresh.IsSuccess || fresh.Data is not Client client)
        {
            return fresh.Error ?? "That kiosk doesn't exist any more.";
        }

        if (wanted.Name != saved.Name)
        {
            client.Name = wanted.Name;
        }

        if (wanted.MusicCacheMb != saved.MusicCacheMb)
        {
            client.MusicCacheLimitMb = int.Parse(wanted.MusicCacheMb);
        }

        if (wanted.AutoRestart != saved.AutoRestart)
        {
            client.AutoRestartEnabled = wanted.AutoRestart;
        }

        if (wanted.RestartEvery != saved.RestartEvery)
        {
            client.AutoRestartIntervalCount = int.Parse(wanted.RestartEvery);
        }

        if (wanted.RestartUnit != saved.RestartUnit)
        {
            client.AutoRestartIntervalUnit = wanted.RestartUnit;
        }

        if (wanted.RestartTime != saved.RestartTime)
        {
            client.AutoRestartTimeOfDay = wanted.RestartTime!.Value;
        }

        return ErrorOf(await _clients.UpdateClientAsync(client));
    }

    // Only what was changed here, so somebody else's change since the page opened isn't undone.
    private async Task<string?> SaveSignInAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Result<Client?> fresh = await _clients.GetClientFromIdAsync(clientId);

        if (!fresh.IsSuccess || fresh.Data is not Client client)
        {
            return fresh.Error ?? "That kiosk doesn't exist any more.";
        }

        return ErrorOf(await _clients.SetClientSignInAsync(clientId, new KioskSignInChoices(
            Changed(saved.SignIn, wanted.SignIn, client.SignInEnabled),
            Changed(saved.SignInWithPin, wanted.SignInWithPin, client.SignInWithPin),
            Changed(saved.SignInWithQr, wanted.SignInWithQr, client.SignInWithQr),
            Changed(saved.SignInIdleMinutes, wanted.SignInIdleMinutes, client.SignInIdleMinutes),
            wanted.SignInScreens.ChangedSince(saved.SignInScreens))));
    }

    private async Task<string?> SaveNightlyTestAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Result<Client?> fresh = await _clients.GetClientFromIdAsync(clientId);

        if (!fresh.IsSuccess || fresh.Data is not Client client)
        {
            return fresh.Error ?? "That kiosk doesn't exist any more.";
        }

        return ErrorOf(await _selfTests.SetNightlyAsync(clientId, new KioskNightlyTestChoices(
            Changed(saved.NightlyTest, wanted.NightlyTest, client.NightlyTestEnabled),
            Changed(saved.NightlyTestAfterRestart, wanted.NightlyTestAfterRestart, client.NightlyTestAfterRestart),
            Changed(saved.NightlyTestTime, wanted.NightlyTestTime, client.NightlyTestTime)!.Value,
            Changed(saved.NightlyTestParts, wanted.NightlyTestParts, client.NightlyTestParts))));
    }

    private async Task<string?> SaveOfflineAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Result<Client?> fresh = await _clients.GetClientFromIdAsync(clientId);

        if (!fresh.IsSuccess || fresh.Data is not Client client)
        {
            return fresh.Error ?? "That kiosk doesn't exist any more.";
        }

        bool enabled = Changed(saved.OfflineEnabled, wanted.OfflineEnabled, client.OfflineFallbackEnabled);
        int after = int.Parse(Changed(saved.OfflineAfterSeconds, wanted.OfflineAfterSeconds, client.OfflineAfterSeconds.ToString()));
        int cache = int.Parse(Changed(saved.OfflineCacheMb, wanted.OfflineCacheMb, client.ProjectionCacheLimitMb.ToString()));

        // Turning it off mustn't fail over an old limit that is out of range now.
        return ErrorOf(await _clients.UpdateOfflineFallbackSettingsAsync(clientId, enabled,
            Math.Clamp(after, KioskOfflineLimits.MinOfflineAfterSeconds, KioskOfflineLimits.MaxOfflineAfterSeconds),
            Math.Max(cache, KioskOfflineLimits.MinCacheLimitMb)));
    }

    // Saved together, so the ones that weren't changed here go back as they are now, not as they
    // were when the page opened.
    private static T Changed<T>(T saved, T wanted, T current) => EqualityComparer<T>.Default.Equals(saved, wanted) ? current : wanted;

    private async Task<string?> SaveLaserAsync(Guid clientId, KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        Result<ZoneScoreboardSettings?> current = await _laser.GetZoneScoreboardSettingsAsync(clientId);

        if (!current.IsSuccess)
        {
            return ErrorOf(current);
        }

        ZoneScoreboardSettings? row = current.Data;

        return ErrorOf(await _laser.UpdateZoneScoreboardSettingsAsync(new ZoneScoreboardSettings
        {
            ClientId = clientId,
            ZoneScoreboardVersion = row?.ZoneScoreboardVersion ?? ZoneScoreboardVersion.Begeara2,
            IsActive = row?.IsActive ?? true,
            SourceIp = Changed(saved.LaserSourceIp, wanted.LaserSourceIp, row?.SourceIp ?? wanted.LaserSourceIp),
            DestinationIp = Changed(saved.LaserDestinationIp, wanted.LaserDestinationIp, row?.DestinationIp ?? wanted.LaserDestinationIp),
            PreferredDeviceMacAddress = Changed(saved.LaserNetworkCard, wanted.LaserNetworkCard, row?.PreferredDeviceMacAddress ?? wanted.LaserNetworkCard) ?? string.Empty,
            UseCaptureFilter = Changed(saved.LaserCaptureFilter, wanted.LaserCaptureFilter, row?.UseCaptureFilter ?? wanted.LaserCaptureFilter),
            PromiscuousCapture = Changed(saved.LaserPromiscuous, wanted.LaserPromiscuous, row?.PromiscuousCapture ?? wanted.LaserPromiscuous)
        }));
    }

    // What the kiosk's own row held that changed, for the message if it can't be saved.
    private static string RowPart(KioskSettingsValues saved, KioskSettingsValues wanted)
    {
        List<string> parts = [];

        if (saved.Name != wanted.Name)
        {
            parts.Add("Name");
        }

        if ((saved.AutoRestart, saved.RestartEvery, saved.RestartUnit, saved.RestartTime) != (wanted.AutoRestart, wanted.RestartEvery, wanted.RestartUnit, wanted.RestartTime))
        {
            parts.Add(parts.Count == 0 ? "Restart schedule" : "restart schedule");
        }

        if (saved.MusicCacheMb != wanted.MusicCacheMb)
        {
            parts.Add(parts.Count == 0 ? "Music cache limit" : "music cache limit");
        }

        return string.Join(" and ", parts);
    }

    // The saved choice stays in the list while it's unplugged; otherwise the box would show
    // something else as chosen.
    private static List<KioskSettingsOption> WithSaved(IEnumerable<KioskSettingsOption> found, string? savedId, string savedName)
    {
        List<KioskSettingsOption> options = [.. found];

        if (savedId is not null && !options.Any(x => x.Id == savedId))
        {
            options.Add(new KioskSettingsOption(savedId, savedName, IsMissing: true));
        }

        return options;
    }

    // TryParse alone also takes "192.168" and "10".
    private static bool IsAddress(string text) =>
        IPAddress.TryParse(text, out _) && (text.Contains(':') || text.Count(x => x == '.') == 3);

    private static bool InRange(string text, int min, int max) => int.TryParse(text, out int number) && number >= min && number <= max;

    private static string? ErrorOf<T>(Result<T> result) => result.IsSuccess ? null : result.Error ?? "Something went wrong.";
}
