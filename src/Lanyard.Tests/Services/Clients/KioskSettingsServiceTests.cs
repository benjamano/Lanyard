using Lanyard.Application.Services;
using Lanyard.Application.Services.ClientReleases;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.Services.LaserGuns;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.DTO.ZoneScoreboard;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Shared.Audio;
using Lanyard.Shared.Enum;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

/// <summary>
/// One Save for every section of a kiosk's page: only what changed is written, a wrong box stops all
/// of it, and a part that fails doesn't take the others with it.
/// </summary>
[TestClass]
public class KioskSettingsServiceTests
{
    private static readonly Guid KioskId = Guid.NewGuid();

    private readonly Mock<IClientService> _clients = new();
    private readonly Mock<ICompanyLocationService> _locations = new();
    private readonly Mock<IClientZoneScoreboardService> _laser = new();
    private readonly Mock<IClientUpdatePolicyService> _updates = new();
    private readonly Mock<IClientReleaseCatalogService> _releases = new();
    private readonly Mock<IGunNameService> _gunNames = new();
    private readonly Mock<IKioskSessionService> _sessions = new();
    private readonly Mock<IKioskSelfTestService> _selfTests = new();

    private readonly GunNameSheet _guns = new() { LocationId = 2, LocationName = "Harbour", Guns = [new(1, "Alpha"), new(2, "")] };

    // What the kiosk's row holds. GetClientFromIdAsync hands out a fresh copy each time.
    private readonly Func<Client> _row = () => new Client
    {
        Id = KioskId,
        CompanyId = 1,
        Name = "Arena PC",
        LocationId = 2,
        MostRecentConnectionId = "now",
        MusicCacheLimitMb = 500,
        OfflineAfterSeconds = 30,
        ProjectionCacheLimitMb = 2048,
        PreferredAudioDeviceId = "tv",
        PreferredAudioDeviceName = "Lobby TV"
    };

    private Client? _written;

    [TestInitialize]
    public void Setup()
    {
        _gunNames.Setup(x => x.GetForKioskAsync(KioskId)).ReturnsAsync(Result<GunNameSheet>.Ok(_guns));
        _gunNames.Setup(x => x.SaveAsync(KioskId, It.IsAny<GunNameSheet>(), It.IsAny<GunNameSheet>())).ReturnsAsync(Result<bool>.Ok(true));
        _clients.Setup(x => x.GetClientFromIdAsync(KioskId)).ReturnsAsync(() => Result<Client?>.Ok(_row()));
        _clients.Setup(x => x.GetClientAvailableAudioDevicesAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientAvailableAudioDevice>>.Ok([]));
        _clients.Setup(x => x.GetClientAvailableDmxDevicesAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientAvailableDmxDevice>>.Ok([]));
        _clients.Setup(x => x.GetClientProjectionSettingsAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientProjectionSettings>>.Ok(
        [
            new() { ClientId = KioskId, DisplayIndex = 0, ProjectionProgram = new ProjectionProgram { Name = "Laser desk" } },
            new() { ClientId = KioskId, DisplayIndex = 1, ProjectionProgram = new ProjectionProgram { Name = "Arena TV" } }
        ]));
        _clients.Setup(x => x.SetClientSignInAsync(KioskId, It.IsAny<KioskSignInChoices>())).ReturnsAsync(Result<bool>.Ok(true));
        _selfTests.Setup(x => x.SetNightlyAsync(KioskId, It.IsAny<KioskNightlyTestChoices>())).ReturnsAsync(Result<bool>.Ok(true));
        _clients.Setup(x => x.SetClientLocationAsync(KioskId, It.IsAny<int?>())).ReturnsAsync(Result<bool>.Ok(true));
        _clients.Setup(x => x.UpdateClientAsync(It.IsAny<Client>()))
            .Callback((Client c) => _written = c)
            .ReturnsAsync((Client c) => Result<Client?>.Ok(c));
        _locations.Setup(x => x.GetLocationsAsync(1)).ReturnsAsync(Result<List<Location>>.Ok(
        [
            new Location { Id = 1, CompanyId = 1, Name = "Riverside", IsActive = true },
            new Location { Id = 2, CompanyId = 1, Name = "Harbour", IsActive = false },
            new Location { Id = 3, CompanyId = 1, Name = "Old town", IsActive = false }
        ]));
        _laser.Setup(x => x.GetZoneScoreboardSettingsAsync(KioskId)).ReturnsAsync(Result<ZoneScoreboardSettings?>.Ok(null));
        _laser.Setup(x => x.GetClientAvailableNetworkInterfacesAsync(KioskId)).ReturnsAsync(Result<List<ClientAvailableNetworkInterface>>.Ok([]));
        _updates.Setup(x => x.GetTargetAsync(KioskId, It.IsAny<CancellationToken>())).ReturnsAsync(Result<ClientUpdateTargetDTO>.Ok(new ClientUpdateTargetDTO()));
        _releases.Setup(x => x.GetReleasesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyList<ClientRelease>>.Ok([new ClientRelease { Version = "1.0.55" }]));
    }

    private KioskSettingsService Service() => new(
        _clients.Object, _locations.Object, _laser.Object, _updates.Object, _releases.Object, _gunNames.Object, _sessions.Object, _selfTests.Object, NullLogger<KioskSettingsService>.Instance);

    private async Task<KioskSettingsView> LoadAsync() => (await Service().GetAsync(KioskId)).Data!;

    private async Task<KioskSettingsSaveResult> SaveAsync(Func<KioskSettingsValues, KioskSettingsValues> change)
    {
        KioskSettingsView view = await LoadAsync();
        return await Service().SaveAsync(KioskId, view, view.Values, change(view.Values));
    }

    [TestMethod]
    public async Task Get_KeepsSavedChoicesThatArentOfferedAnyMore()
    {
        KioskSettingsView view = await LoadAsync();

        CollectionAssert.AreEqual(new[] { "Harbour (closed)", "Riverside" }, view.Locations.Select(x => x.Name).ToArray());
        Assert.AreEqual(new KioskSettingsOption("tv", "Lobby TV", IsMissing: true), view.AudioDevices.Single());
    }

    [TestMethod]
    public async Task Get_AKioskThatDoesntExist_Fails()
    {
        _clients.Setup(x => x.GetClientFromIdAsync(KioskId)).ReturnsAsync(Result<Client?>.Ok(null));

        Assert.IsFalse((await Service().GetAsync(KioskId)).IsSuccess);
    }

    [TestMethod]
    public async Task Get_WhenTheReleasesCantBeRead_TheRestStillLoads()
    {
        _releases.Setup(x => x.GetReleasesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyList<ClientRelease>>.Fail("GitHub is down"));

        KioskSettingsView view = await LoadAsync();

        Assert.AreEqual("Arena PC", view.Values.Name);
        Assert.IsNull(view.UpdateTarget);
        Assert.AreEqual("GitHub is down", view.UpdatesProblem);
    }

    private static KioskScreenSignIns HideFirst => KioskScreenSignIns.None.With(0, KioskSignInMode.HideEverything);

    [TestMethod]
    public async Task Save_SignIn_IsWrittenAndToldToOpenScreens()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { SignIn = true, SignInIdleMinutes = 5, SignInScreens = v.SignInScreens.With(0, KioskSignInMode.HideEverything) });

        Assert.AreEqual(0, result.FieldErrors.Count + result.Problems.Count);
        _clients.Verify(x => x.SetClientSignInAsync(KioskId, It.Is<KioskSignInChoices>(s => s.Enabled && s.WithPin && !s.WithQr && s.IdleMinutes == 5
            && s.Screens.SequenceEqual(new KioskScreenSignIn[] { new(0, KioskSignInMode.HideEverything, true) }))), Times.Once);
        _sessions.Verify(x => x.SettingsChangedAsync(KioskId), Times.Once);
    }

    [TestMethod]
    public async Task Save_SignIn_KeepsWhatSomebodyElseChangedSinceThePageOpened()
    {
        int minutes = 2;
        _clients.Setup(x => x.GetClientFromIdAsync(KioskId)).ReturnsAsync(() =>
        {
            Client now = _row();
            now.SignInEnabled = true;
            now.SignInIdleMinutes = minutes;
            return Result<Client?>.Ok(now);
        });

        KioskSettingsView view = await LoadAsync();
        minutes = 15;

        await Service().SaveAsync(KioskId, view, view.Values, view.Values with { SignInScreens = view.Values.SignInScreens.With(1, KioskSignInMode.HideEverything) });

        _clients.Verify(x => x.SetClientSignInAsync(KioskId, It.Is<KioskSignInChoices>(s => s.Enabled && s.IdleMinutes == 15
            && s.Screens.SequenceEqual(new KioskScreenSignIn[] { new(1, KioskSignInMode.HideEverything, true) }))), Times.Once);
    }

    [TestMethod]
    public async Task Save_SomethingElse_LeavesSignInAlone()
    {
        await SaveAsync(v => v with { MusicCacheMb = "600" });

        _clients.Verify(x => x.SetClientSignInAsync(It.IsAny<Guid>(), It.IsAny<KioskSignInChoices>()), Times.Never);
        _sessions.Verify(x => x.SettingsChangedAsync(It.IsAny<Guid>()), Times.Never);
    }

    // A screen with nothing to press can only be signed in on with a phone, and every kiosk needs one way in.
    [TestMethod]
    [DataRow(true, false, true, null)]
    [DataRow(false, true, false, null)]
    [DataRow(true, true, false, null)]
    [DataRow(false, false, true, nameof(KioskSettingsValues.SignInWithPin))]
    [DataRow(true, false, false, nameof(KioskSettingsValues.SignInWithQr))]
    public async Task Save_WaysToSignIn(bool pin, bool qr, bool hasInput, string? wrong)
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with
        {
            SignIn = true,
            SignInWithPin = pin,
            SignInWithQr = qr,
            SignInScreens = v.SignInScreens.With(new KioskScreenSignIn(0, KioskSignInMode.HideEverything, hasInput))
        });

        CollectionAssert.AreEqual(wrong is null ? [] : new[] { wrong }, result.FieldErrors.Keys.ToArray());
        _clients.Verify(x => x.SetClientSignInAsync(KioskId, It.Is<KioskSignInChoices>(s => s.WithPin == pin && s.WithQr == qr && s.Screens.Single().HasInput == hasInput)),
            wrong is null ? Times.Once : Times.Never);
    }

    [TestMethod]
    [DataRow(true, true, 3, nameof(KioskSettingsValues.SignInIdleMinutes))]
    [DataRow(true, false, 2, nameof(KioskSettingsValues.SignInScreens))]
    [DataRow(false, true, 2, nameof(KioskSettingsValues.SignIn))]
    public async Task Save_SignInThatCouldntWork_SavesNothing(bool hasLocation, bool hasScreen, int minutes, string field)
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with
        {
            Name = "Renamed",
            SignIn = true,
            SignInIdleMinutes = minutes,
            LocationId = hasLocation ? v.LocationId : null,
            SignInScreens = hasScreen ? HideFirst : KioskScreenSignIns.None
        });

        CollectionAssert.AreEqual(new[] { field }, result.FieldErrors.Keys.ToArray());
        Assert.IsNull(_written);
    }

    [TestMethod]
    public void SignInScreens_ReadAgain_KeepsOnlyTheScreensChangedHere()
    {
        KioskSettingsValues saved = new() { SignInScreens = HideFirst };
        KioskSettingsValues here = saved with { SignInScreens = HideFirst.With(1, KioskSignInMode.HideEverything) };
        KioskSettingsValues read = saved with { SignInScreens = KioskScreenSignIns.None };

        KioskScreenSignIns result = here.Over(saved, read).SignInScreens;

        Assert.AreEqual(KioskSignInMode.Off, result.ModeOf(0));
        Assert.AreEqual(KioskSignInMode.HideEverything, result.ModeOf(1));
        Assert.AreEqual(KioskScreenSignIns.None, KioskScreenSignIns.None.With(2, KioskSignInMode.Off), "No sign-in is the same as not being listed.");
        Assert.AreNotEqual(KioskScreenSignIns.None, KioskScreenSignIns.None.With(new KioskScreenSignIn(2, KioskSignInMode.Off, HasInput: false)), "Nothing to press is worth saving.");
    }

    [TestMethod]
    public async Task Save_WritesOnlyWhatChanged()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { Name = "Arena 2" });

        Assert.AreEqual("Arena 2", _written!.Name);
        Assert.AreEqual("now", _written.MostRecentConnectionId);
        Assert.AreEqual("Arena 2", result.Saved.Name);
        Assert.AreEqual(0, result.Notes.Count);

        _clients.Verify(x => x.SetClientLocationAsync(It.IsAny<Guid>(), It.IsAny<int?>()), Times.Never);
        _clients.Verify(x => x.SetClientPartyRoomAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        _clients.Verify(x => x.SetClientPreferredAudioDeviceAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
        _clients.Verify(x => x.SetClientEqualiserAsync(It.IsAny<Guid>(), It.IsAny<MusicEqualiserSettings>()), Times.Never);
        _clients.Verify(x => x.UpdateOfflineFallbackSettingsAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        _laser.Verify(x => x.UpdateZoneScoreboardSettingsAsync(It.IsAny<ZoneScoreboardSettings>()), Times.Never);
        _updates.Verify(x => x.SetUpdateRingAsync(It.IsAny<Guid>(), It.IsAny<ClientUpdateRing>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task Save_AWrongBox_SavesNothing()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with
        {
            Name = " ",
            LocationId = 1,
            MusicCacheMb = "10",
            AutoRestart = true,
            RestartEvery = "0",
            RestartTime = null,
            LaserSourceIp = "arena",
            LaserDestinationIp = "192.168",
            OfflineEnabled = true,
            OfflineAfterSeconds = "5",
            OfflineCacheMb = "lots",
            UpdateRing = ClientUpdateRing.Pinned,
            PinnedVersion = "0.0.1"
        });

        CollectionAssert.AreEquivalent(
            new[] { "Name", "MusicCacheMb", "RestartEvery", "RestartTime", "OfflineAfterSeconds", "OfflineCacheMb", "LaserSourceIp", "LaserDestinationIp", "PinnedVersion" },
            result.FieldErrors.Keys.ToArray());
        Assert.AreEqual("Arena PC", result.Saved.Name);
        Assert.IsNull(_written);
        _clients.Verify(x => x.SetClientLocationAsync(It.IsAny<Guid>(), It.IsAny<int?>()), Times.Never);
    }

    // The box can't be seen, so an error on it would stop the save without saying why.
    [TestMethod]
    public async Task Save_AWrongBoxThatIsHidden_IsLeftAsSaved()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with
        {
            Name = "Arena 2",
            AutoRestart = false,
            RestartEvery = "",
            RestartTime = null,
            OfflineEnabled = false,
            OfflineAfterSeconds = "",
            OfflineCacheMb = "lots"
        });

        Assert.AreEqual(0, result.FieldErrors.Count);
        Assert.AreEqual("Arena 2", result.Saved.Name);
        Assert.AreEqual("30", result.Saved.OfflineAfterSeconds);
        Assert.IsNotNull(result.Saved.RestartTime);
    }

    [TestMethod]
    public async Task Save_AMonthlyRestart_DoesntCheckTheHiddenNumber()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { AutoRestart = true, RestartUnit = RestartIntervalUnit.Month, RestartEvery = "" });

        Assert.AreEqual(0, result.FieldErrors.Count);
        Assert.AreEqual(RestartIntervalUnit.Month, _written!.AutoRestartIntervalUnit);
    }

    [TestMethod]
    public async Task Save_TheNightlyTest_IsOffAtFirst_AndSavedByItself()
    {
        Assert.IsFalse((await LoadAsync()).Values.NightlyTest);

        KioskSettingsSaveResult result = await SaveAsync(v => v with { NightlyTest = true, NightlyTestAfterRestart = false, NightlyTestTime = new TimeOnly(3, 0), NightlyTestParts = SelfTestParts.Speakers });

        Assert.AreEqual(0, result.FieldErrors.Count);
        Assert.IsTrue(result.Saved.NightlyTest);
        _selfTests.Verify(x => x.SetNightlyAsync(KioskId, new KioskNightlyTestChoices(true, false, new TimeOnly(3, 0), SelfTestParts.Speakers)), Times.Once);
        Assert.IsNull(_written, "Nothing else changed");
    }

    [TestMethod]
    public async Task Save_TheNightlyTest_NeedsATimeAndSomethingToTest()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { NightlyTest = true, NightlyTestTime = null });

        CollectionAssert.AreEquivalent(new[] { "NightlyTestParts", "NightlyTestTime" }, result.FieldErrors.Keys.ToArray());
        _selfTests.Verify(x => x.SetNightlyAsync(It.IsAny<Guid>(), It.IsAny<KioskNightlyTestChoices>()), Times.Never);

        // After the restart, its own time isn't used.
        result = await SaveAsync(v => v with { AutoRestart = true, NightlyTest = true, NightlyTestAfterRestart = true, NightlyTestTime = null, NightlyTestParts = SelfTestParts.Speakers });
        Assert.AreEqual(0, result.FieldErrors.Count);
        Assert.IsNotNull(result.Saved.NightlyTestTime);

        // Turned off again, the boxes can't be seen.
        Assert.AreEqual(0, (await SaveAsync(v => v with { NightlyTestTime = null, Name = "Arena 2" })).FieldErrors.Count);
    }

    [TestMethod]
    public async Task Save_ADmxDeviceThatHasGone_ChangesNothing()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { DmxDeviceId = Guid.NewGuid() });

        CollectionAssert.AreEqual(new[] { "Lighting: that DMX device isn't connected any more." }, result.Problems.ToArray());
        _clients.Verify(x => x.SetClientPrimaryDmxDeviceAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    [TestMethod]
    public async Task Save_AnOldLimitBelowTheMinimum_DoesntStopARename()
    {
        KioskSettingsView view = await LoadAsync();
        KioskSettingsValues saved = view.Values with { MusicCacheMb = "10", OfflineCacheMb = "100" };

        KioskSettingsSaveResult result = await Service().SaveAsync(KioskId, view, saved, saved with { Name = "Arena 2" });

        Assert.AreEqual(0, result.FieldErrors.Count);
        Assert.AreEqual("Arena 2", _written!.Name);
        Assert.AreEqual(500, _written.MusicCacheLimitMb);
    }

    [TestMethod]
    public async Task Save_APartThatFails_LeavesTheOthersSaved()
    {
        _clients.Setup(x => x.SetClientLocationAsync(KioskId, 1)).ReturnsAsync(Result<bool>.Fail("No such location."));

        KioskSettingsSaveResult result = await SaveAsync(v => v with { LocationId = 1, Name = "Arena 2" });

        CollectionAssert.AreEqual(new[] { "Location: No such location." }, result.Problems.ToArray());
        Assert.AreEqual(2, result.Saved.LocationId);
        Assert.AreEqual("Arena 2", result.Saved.Name);
    }

    [TestMethod]
    public async Task Save_SaysWhatDoesntApplyStraightAway()
    {
        _clients.Setup(x => x.SetClientPreferredAudioDeviceAsync(KioskId, null, null)).ReturnsAsync(Result<bool>.Ok(false));
        _updates.Setup(x => x.SetUpdateRingAsync(KioskId, ClientUpdateRing.Pinned, "1.0.55", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<ClientUpdateTargetDTO>.Ok(new ClientUpdateTargetDTO { TargetVersion = "1.0.55", ReportedVersion = "1.0.50" }));

        KioskSettingsSaveResult result = await SaveAsync(v => v with
        {
            AutoRestart = true,
            AudioDeviceId = null,
            UpdateRing = ClientUpdateRing.Pinned,
            PinnedVersion = "1.0.55"
        });

        CollectionAssert.AreEqual(new[]
        {
            "The restart schedule applies when the kiosk next restarts.",
            "The audio output applies when the kiosk next connects.",
            "The kiosk moves to v1.0.55 when it next restarts."
        }, result.Notes.ToArray());
        Assert.AreEqual("1.0.55", result.UpdateTarget!.TargetVersion);
        Assert.AreEqual(0, result.Problems.Count);
    }

    [TestMethod]
    public async Task Save_LaserTag_KeepsWhatThePageDoesntShow()
    {
        _laser.Setup(x => x.GetZoneScoreboardSettingsAsync(KioskId)).ReturnsAsync(() => Result<ZoneScoreboardSettings?>.Ok(new ZoneScoreboardSettings
        {
            ClientId = KioskId,
            SourceIp = "192.168.0.10",
            PreferredDeviceMacAddress = "AABBCCDDEEFF",
            IsActive = false
        }));
        ZoneScoreboardSettings? sent = null;
        _laser.Setup(x => x.UpdateZoneScoreboardSettingsAsync(It.IsAny<ZoneScoreboardSettings>()))
            .Callback((ZoneScoreboardSettings s) => sent = s)
            .ReturnsAsync(Result<bool>.Ok(true));

        await SaveAsync(v => v with { LaserDestinationIp = "192.168.0.255" });

        Assert.AreEqual("192.168.0.10", sent!.SourceIp);
        Assert.AreEqual("192.168.0.255", sent.DestinationIp);
        Assert.AreEqual("AABBCCDDEEFF", sent.PreferredDeviceMacAddress);
        Assert.IsFalse(sent.IsActive);
    }

    [TestMethod]
    public async Task Save_NoDmxDevice_ClearsTheSavedOne()
    {
        Guid device = Guid.NewGuid();
        _clients.Setup(x => x.GetClientAvailableDmxDevicesAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientAvailableDmxDevice>>.Ok(
            [new ClientAvailableDmxDevice { Id = device, Name = "ENTTEC", IsPrimaryDevice = true, IsActive = true }]));
        _clients.Setup(x => x.RemoveClientPrimaryDevice(KioskId, device)).ReturnsAsync(Result<bool>.Ok(true));

        KioskSettingsSaveResult result = await SaveAsync(v => v with { DmxDeviceId = null });

        Assert.AreEqual(0, result.Problems.Count);
        _clients.Verify(x => x.RemoveClientPrimaryDevice(KioskId, device), Times.Once);
    }

    [TestMethod]
    public async Task Save_LaserTag_KeepsAChangeMadeSomewhereElse()
    {
        string source = "192.168.0.10";
        _laser.Setup(x => x.GetZoneScoreboardSettingsAsync(KioskId)).ReturnsAsync(() => Result<ZoneScoreboardSettings?>.Ok(
            new ZoneScoreboardSettings { ClientId = KioskId, SourceIp = source, PreferredDeviceMacAddress = string.Empty, PromiscuousCapture = true }));
        ZoneScoreboardSettings? sent = null;
        _laser.Setup(x => x.UpdateZoneScoreboardSettingsAsync(It.IsAny<ZoneScoreboardSettings>()))
            .Callback((ZoneScoreboardSettings s) => sent = s)
            .ReturnsAsync(Result<bool>.Ok(true));

        KioskSettingsView view = await LoadAsync();
        source = "192.168.0.99";
        await Service().SaveAsync(KioskId, view, view.Values, view.Values with { LaserPromiscuous = false });

        Assert.AreEqual("192.168.0.99", sent!.SourceIp);
        Assert.IsFalse(sent.PromiscuousCapture);
    }

    [TestMethod]
    public async Task Save_GunNames_OnlyWhenOneChanged()
    {
        await SaveAsync(v => v with { Name = "Arena 2", GunNames = v.GunNames.With(3, "") });
        _gunNames.Verify(x => x.SaveAsync(It.IsAny<Guid>(), It.IsAny<GunNameSheet>(), It.IsAny<GunNameSheet>()), Times.Never);

        KioskSettingsSaveResult result = await SaveAsync(v => v with { GunNames = v.GunNames.With(2, "Cobra") });

        Assert.AreEqual("Cobra", result.Saved.GunNames.NameOf(2));
        _gunNames.Verify(x => x.SaveAsync(KioskId, _guns, It.Is<GunNameSheet>(g => g.NameOf(2) == "Cobra")), Times.Once);
    }

    [TestMethod]
    public async Task Save_TwoGunsWithOneName_SavesNothing()
    {
        KioskSettingsSaveResult result = await SaveAsync(v => v with { Name = "Arena 2", GunNames = v.GunNames.With(2, "alpha") });

        Assert.IsTrue(result.FieldErrors.ContainsKey(nameof(KioskSettingsValues.GunNames)));
        Assert.IsNull(_written);
    }

    [TestMethod]
    public async Task Save_ANewLocation_NamesTheOldOnesGunsFirst_ThenRefreshesTheLiveNames()
    {
        List<string> order = [];
        _clients.Setup(x => x.SetClientLocationAsync(KioskId, 1)).Callback(() => order.Add("location")).ReturnsAsync(Result<bool>.Ok(true));
        _gunNames.Setup(x => x.SaveAsync(KioskId, It.IsAny<GunNameSheet>(), It.IsAny<GunNameSheet>())).Callback(() => order.Add("names")).ReturnsAsync(Result<bool>.Ok(true));
        _gunNames.Setup(x => x.KioskMoved()).Callback(() => order.Add("moved"));

        await SaveAsync(v => v with { LocationId = 1, GunNames = v.GunNames.With(2, "Cobra") });

        Assert.AreEqual("names, location, moved", string.Join(", ", order));
    }

    [TestMethod]
    public async Task Save_Offline_KeepsAChangeMadeSomewhereElse()
    {
        KioskSettingsView view = await LoadAsync();
        Client changed = _row();
        changed.OfflineFallbackEnabled = true;
        changed.OfflineAfterSeconds = 90;
        _clients.Setup(x => x.GetClientFromIdAsync(KioskId)).ReturnsAsync(Result<Client?>.Ok(changed));
        _clients.Setup(x => x.UpdateOfflineFallbackSettingsAsync(KioskId, true, 90, 4096)).ReturnsAsync(Result<bool>.Ok(true));
        KioskSettingsValues saved = view.Values with { OfflineEnabled = true };

        KioskSettingsSaveResult result = await Service().SaveAsync(KioskId, view, saved, saved with { OfflineCacheMb = "4096" });

        Assert.AreEqual(0, result.Problems.Count);
        _clients.Verify(x => x.UpdateOfflineFallbackSettingsAsync(KioskId, true, 90, 4096), Times.Once);
    }

    [TestMethod]
    public async Task Save_ADmxDevice_SaysWhenItApplies()
    {
        Guid device = Guid.NewGuid();
        _clients.Setup(x => x.GetClientAvailableDmxDevicesAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientAvailableDmxDevice>>.Ok(
            [new ClientAvailableDmxDevice { Id = device, Name = "ENTTEC", IsActive = true }]));
        _clients.Setup(x => x.SetClientPrimaryDmxDeviceAsync(KioskId, device)).ReturnsAsync(Result<bool>.Ok(true));

        KioskSettingsSaveResult result = await SaveAsync(v => v with { DmxDeviceId = device });

        CollectionAssert.AreEqual(new[] { "The DMX device applies when the kiosk next connects." }, result.Notes.ToArray());
    }

    [TestMethod]
    public async Task Get_WhenTheAudioDevicesCantBeRead_SaysSo()
    {
        _clients.Setup(x => x.GetClientAvailableAudioDevicesAsync(KioskId)).ReturnsAsync(Result<IEnumerable<ClientAvailableAudioDevice>>.Fail("Timed out."));

        Assert.AreEqual("Timed out.", (await LoadAsync()).AudioProblem);
    }

    [TestMethod]
    public void Over_KeepsOnlyTheBoxesThatWereChanged()
    {
        KioskSettingsValues saved = new() { Name = "Arena", LaserSourceIp = "192.168.0.10", LocationId = 1 };
        KioskSettingsValues typed = saved with { Name = "Arena 2", LocationId = null };
        KioskSettingsValues read = saved with { LaserSourceIp = "192.168.0.99", LocationId = 3 };

        KioskSettingsValues result = typed.Over(saved, read);

        Assert.AreEqual(read with { Name = "Arena 2", LocationId = null }, result);
        Assert.AreEqual("Arena", read.Name);
    }
}
