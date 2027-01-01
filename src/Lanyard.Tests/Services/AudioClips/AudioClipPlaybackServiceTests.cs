using Lanyard.Tests.TestUtilities;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Shared.SignalR;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.AudioClips;

[TestClass]
public class AudioClipPlaybackServiceTests
{
    private static readonly DateTime Now = new(2026, 10, 16, 21, 45, 0, DateTimeKind.Utc);

    // SignalRControlHub's connection set is process-static; the service exposes a seam instead.
    private sealed class TestService(ISystemDbContextFactory factory, IHubContext<SignalRControlHub> hub, TimeProvider clock,
        Lanyard.Application.Services.Projection.Bindings.IProjectionBindingResolver? bindings = null,
        Lanyard.Application.Services.Speech.ISpeechRenderService? speech = null,
        Lanyard.Application.Services.Speech.ILiveSpeechStore? live = null)
        : AudioClipPlaybackService(factory, hub, clock, NullLogger<AudioClipPlaybackService>.Instance, bindings, speech, live)
    {
        public HashSet<string> Connected { get; } = [];

        protected override bool IsConnected(string? connectionId) => connectionId is not null && Connected.Contains(connectionId);
    }

    private sealed class Setup
    {
        public required DbContextOptions<ApplicationDbContext> Options { get; init; }
        public required TestService Service { get; init; }
        public required Company Company { get; init; }
        public required Location Ipswich { get; init; }
        public required Location Norwich { get; init; }
        public required Guid ClipId { get; init; }
        public required Dictionary<string, List<(string Method, object?[] Args)>> Sent { get; init; }
        public required Mock<IHubClients> HubClients { get; init; }
    }

    private static async Task<Setup> SeedAsync(int? clipLocation = null, Mock<Lanyard.Application.Services.Projection.Bindings.IProjectionBindingResolver>? bindings = null, string? speechText = null)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location ipswich) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        Location norwich;
        Guid clipId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            norwich = new Location { CompanyId = company.Id, Name = "Norwich", IsActive = true };
            ctx.Locations.Add(norwich);
            await ctx.SaveChangesAsync();
            await TestFeatures.SwitchOnEverywhereAsync(ctx);

            FileMetadata file = new() { Id = Guid.NewGuid(), CompanyId = company.Id, FileName = "closing.mp3", FilePath = "closing.mp3", IsActive = true };
            ctx.FileMetadata.Add(file);
            ctx.AudioClips.Add(new AudioClip
            {
                Id = clipId,
                CompanyId = company.Id,
                Name = "Closing time",
                FileMetadataId = file.Id,
                DurationSeconds = 12,
                Volume = 90,
                LocationId = clipLocation == 1 ? ipswich.Id : clipLocation == 2 ? norwich.Id : null,
                CreateDate = Now,
                Kind = speechText is null ? AudioClipKind.File : AudioClipKind.Speech,
                SpeechText = speechText,
                SpeechFallbackText = speechText is null ? null : "Can the birthday party please come to the arena.",
                SpeechVoiceId = speechText is null ? null : "piper-cori"
            });
            await ctx.SaveChangesAsync();
        }

        Dictionary<string, List<(string, object?[])>> sent = [];
        Mock<IHubClients> hubClients = new();
        hubClients.Setup(c => c.Client(It.IsAny<string>())).Returns<string>(connectionId =>
        {
            Mock<ISingleClientProxy> proxy = new();
            proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback<string, object?[], CancellationToken>((method, args, _) =>
                {
                    if (!sent.TryGetValue(connectionId, out List<(string, object?[])>? calls))
                    {
                        sent[connectionId] = calls = [];
                    }

                    calls.Add((method, args));
                })
                .Returns(Task.CompletedTask);

            return proxy.Object;
        });

        Mock<IHubContext<SignalRControlHub>> hub = new();
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        TestService service = bindings is null
            ? new(SchedulingTestHelpers.GetFactory(options), hub.Object, new TestClock(Now))
            : new(SchedulingTestHelpers.GetFactory(options), hub.Object, new TestClock(Now), bindings.Object,
                new Lanyard.Application.Services.Speech.SpeechRenderService([new Lanyard.Tests.Services.Speech.FakeSpeechEngine()], NullLogger<Lanyard.Application.Services.Speech.SpeechRenderService>.Instance),
                new Lanyard.Application.Services.Speech.LiveSpeechStore());

        return new Setup
        {
            Options = options,
            Service = service,
            Company = company,
            Ipswich = ipswich,
            Norwich = norwich,
            ClipId = clipId,
            Sent = sent,
            HubClients = hubClients
        };
    }

    private static async Task<Guid> AddKioskAsync(Setup s, string name, Location location, string? version = AudioClipFormats.MinimumClientVersion, bool connected = true, int? companyId = null)
    {
        Guid id = Guid.NewGuid();
        string connectionId = $"conn-{name}";

        await using ApplicationDbContext ctx = new(s.Options);
        ctx.Clients.Add(new Client
        {
            Id = id,
            CompanyId = companyId ?? s.Company.Id,
            Name = name,
            LocationId = location.Id,
            MostRecentConnectionId = connectionId,
            ReportedClientVersion = version
        });
        await ctx.SaveChangesAsync();

        if (connected)
        {
            s.Service.Connected.Add(connectionId);
        }

        return id;
    }

    private static AudioClipPlayRequest Request(Setup s, params Guid[] kiosks) =>
        new(s.ClipId, kiosks, s.Company.Id, AudioClipPlaySource.Manual, "user-1");

    [TestMethod]
    public async Task Play_SendsTheClipToTheKiosksConnection()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby));

        Assert.IsTrue(result.IsSuccess, result.Error);
        AudioClipKioskOutcome outcome = result.Data!.Single();
        Assert.AreEqual(AudioClipPlayStatus.Sent, outcome.Status);

        (string method, object?[] args) = s.Sent["conn-Lobby"].Single();
        Assert.AreEqual(ClientHubMethods.PlayAudioClip, method);

        AudioClipPlayCommand command = (AudioClipPlayCommand)args.Single()!;
        Assert.AreEqual(outcome.PlayId, command.PlayId);
        Assert.AreEqual(s.ClipId, command.ClipId);
        Assert.AreEqual(".mp3", command.FileExtension);
        Assert.AreEqual(90, command.Volume);
        Assert.AreEqual(12, command.DurationSeconds);
    }

    [TestMethod]
    public async Task Play_UsesTheCompanyDuckDefaults_WhenTheClipHasNone()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        await s.Service.PlayAsync(Request(s, lobby));

        AudioClipPlayCommand command = (AudioClipPlayCommand)s.Sent["conn-Lobby"].Single().Args.Single()!;
        Assert.AreEqual(AudioClipDefaults.DuckToPercent, command.DuckToPercent);
        Assert.AreEqual(AudioClipDefaults.FadeDownMs, command.FadeDownMs);
        Assert.AreEqual(AudioClipDefaults.FadeUpMs, command.FadeUpMs);
    }

    [TestMethod]
    public async Task Play_UsesTheClipsOwnDuck_WhenSet()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            AudioClip clip = await ctx.AudioClips.SingleAsync();
            clip.DuckToPercent = 0;
            clip.FadeDownMs = 200;
            clip.FadeUpMs = 3000;
            await ctx.SaveChangesAsync();
        }

        await s.Service.PlayAsync(Request(s, lobby));

        AudioClipPlayCommand command = (AudioClipPlayCommand)s.Sent["conn-Lobby"].Single().Args.Single()!;
        Assert.AreEqual(0, command.DuckToPercent);
        Assert.AreEqual(200, command.FadeDownMs);
        Assert.AreEqual(3000, command.FadeUpMs);
    }

    [TestMethod]
    public async Task Play_RecordsEachKioskAndHowItWent()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid bar = await AddKioskAsync(s, "Bar", s.Ipswich, connected: false);
        Guid old = await AddKioskAsync(s, "Old", s.Ipswich, version: "1.0.41");
        Guid unreported = await AddKioskAsync(s, "Unreported", s.Ipswich, version: null);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby, bar, old, unreported));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(AudioClipPlayStatus.Sent, result.Data!.Single(x => x.ClientId == lobby).Status);
        Assert.AreEqual(AudioClipPlayStatus.Offline, result.Data!.Single(x => x.ClientId == bar).Status);
        Assert.AreEqual(AudioClipPlayStatus.OutdatedKiosk, result.Data!.Single(x => x.ClientId == old).Status);
        Assert.AreEqual(AudioClipPlayStatus.OutdatedKiosk, result.Data!.Single(x => x.ClientId == unreported).Status);
        CollectionAssert.AreEquivalent(new[] { "conn-Lobby" }, s.Sent.Keys.ToArray());

        await using ApplicationDbContext ctx = new(s.Options);
        List<AudioClipPlay> plays = await ctx.AudioClipPlays.ToListAsync();
        Assert.AreEqual(4, plays.Count);
        Assert.IsTrue(plays.All(x => x.Source == AudioClipPlaySource.Manual && x.TriggeredByUserId == "user-1"));
        Assert.IsNull(plays.Single(x => x.ClientId == lobby).FinishedAtUtc);
        Assert.IsNotNull(plays.Single(x => x.ClientId == bar).FinishedAtUtc);
    }

    [TestMethod]
    public async Task Play_RefusesAClipLimitedToAnotherLocation()
    {
        Setup s = await SeedAsync(clipLocation: 2);
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby));

        AudioClipKioskOutcome outcome = result.Data!.Single();
        Assert.AreEqual(AudioClipPlayStatus.Failed, outcome.Status);
        StringAssert.Contains(outcome.Error, "Norwich");
        Assert.AreEqual(0, s.Sent.Count);
    }

    [TestMethod]
    public async Task Play_PlaysAClipLimitedToTheKiosksOwnLocation()
    {
        Setup s = await SeedAsync(clipLocation: 1);
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby));

        Assert.AreEqual(AudioClipPlayStatus.Sent, result.Data!.Single().Status);
    }

    [TestMethod]
    public async Task Play_IgnoresAnotherCompanysKiosk()
    {
        Setup s = await SeedAsync();
        Company other;
        await using (ApplicationDbContext ctx = new(s.Options))
        {
            other = new Company { Name = "Rival", IsActive = true };
            ctx.Companies.Add(other);
            await ctx.SaveChangesAsync();
        }

        Guid theirs = await AddKioskAsync(s, "Theirs", s.Ipswich, companyId: other.Id);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, theirs));

        Assert.AreEqual(AudioClipPlayStatus.Failed, result.Data!.Single().Status);
        Assert.IsNull(result.Data!.Single().PlayId);
        Assert.AreEqual(0, s.Sent.Count);
    }

    [TestMethod]
    public async Task Play_FailsForAnotherCompanysClip()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(new AudioClipPlayRequest(s.ClipId, [lobby], s.Company.Id + 1, AudioClipPlaySource.Manual, null));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, s.Sent.Count);
    }

    [TestMethod]
    public async Task Play_FailsForADeletedClip()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            (await ctx.AudioClips.SingleAsync()).DeleteDate = Now;
            await ctx.SaveChangesAsync();
        }

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby));

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task Play_FailsWhenNoKioskIsChosen()
    {
        Setup s = await SeedAsync();

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s));

        Assert.IsFalse(result.IsSuccess);
    }

    private static async Task SwitchOffAudioClipsAsync(Setup s)
    {
        await using ApplicationDbContext ctx = new(s.Options);
        await TestFeatures.SwitchOffForCompanyAsync(ctx, s.Company.Id, CompanyFeature.AudioClips);
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task Play_FailsAndSendsNothing_WhenTheCompanyHasAudioClipsSwitchedOff()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        await SwitchOffAudioClipsAsync(s);

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, s.Sent.Count);
        Assert.IsNull(s.Service.GetNowPlaying(lobby));

        await using ApplicationDbContext ctx = new(s.Options);
        Assert.AreEqual(0, await ctx.AudioClipPlays.CountAsync());
    }

    [TestMethod]
    public async Task Play_RefusesAKioskAtALocationWithAudioClipsOff_ButStillPlaysElsewhere()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid cafe = await AddKioskAsync(s, "Cafe", s.Norwich);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            ctx.LocationFeatureSettings.RemoveRange(ctx.LocationFeatureSettings.Where(x => x.LocationId == s.Norwich.Id && x.Feature == CompanyFeature.AudioClips));
            await ctx.SaveChangesAsync();
        }

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(Request(s, lobby, cafe));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(AudioClipPlayStatus.Sent, result.Data!.Single(x => x.ClientId == lobby).Status);
        AudioClipKioskOutcome refused = result.Data!.Single(x => x.ClientId == cafe);
        Assert.AreEqual(AudioClipPlayStatus.Failed, refused.Status);
        StringAssert.Contains(refused.Error, "switched on for this kiosk's location");
    }

    [TestMethod]
    public async Task Play_ANewClipReplacesWhatTheKioskIsPlaying()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Guid first = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;
        Guid second = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;

        Assert.AreNotEqual(first, second);
        Assert.AreEqual(second, s.Service.GetNowPlaying(lobby)!.PlayId);
    }

    [TestMethod]
    public async Task Report_UpdatesThePlayAndClearsNowPlayingWhenItEnds()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid playId = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;
        List<Guid> changed = [];
        s.Service.OnClipPlaybackChanged += changed.Add;

        await s.Service.ReportFromClientAsync(lobby, new AudioClipPlaybackReport { PlayId = playId, Status = AudioClipPlaybackStatus.Playing });
        Assert.AreEqual(AudioClipPlayStatus.Playing, s.Service.GetNowPlaying(lobby)!.Status);

        await s.Service.ReportFromClientAsync(lobby, new AudioClipPlaybackReport { PlayId = playId, Status = AudioClipPlaybackStatus.Finished });

        Assert.IsNull(s.Service.GetNowPlaying(lobby));
        CollectionAssert.AreEqual(new[] { lobby, lobby }, changed);

        await using ApplicationDbContext ctx = new(s.Options);
        AudioClipPlay play = await ctx.AudioClipPlays.SingleAsync();
        Assert.AreEqual(AudioClipPlayStatus.Finished, play.Status);
        Assert.AreEqual(Now, play.FinishedAtUtc);
    }

    [TestMethod]
    public async Task Report_FromAKioskThePlayWasNotSentTo_IsIgnored()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid bar = await AddKioskAsync(s, "Bar", s.Ipswich);
        Guid playId = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;

        Result<bool> result = await s.Service.ReportFromClientAsync(bar, new AudioClipPlaybackReport { PlayId = playId, Status = AudioClipPlaybackStatus.Failed, Error = "spoofed" });

        Assert.IsTrue(result.IsSuccess);
        Assert.IsFalse(result.Data);

        await using ApplicationDbContext ctx = new(s.Options);
        Assert.AreEqual(AudioClipPlayStatus.Sent, (await ctx.AudioClipPlays.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task Report_AfterThePlayEnded_DoesNotReopenIt()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid playId = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;

        await s.Service.ReportFromClientAsync(lobby, new AudioClipPlaybackReport { PlayId = playId, Status = AudioClipPlaybackStatus.Stopped });
        Result<bool> late = await s.Service.ReportFromClientAsync(lobby, new AudioClipPlaybackReport { PlayId = playId, Status = AudioClipPlaybackStatus.Playing });

        Assert.IsFalse(late.Data);

        await using ApplicationDbContext ctx = new(s.Options);
        Assert.AreEqual(AudioClipPlayStatus.Stopped, (await ctx.AudioClipPlays.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task Report_ForACutOffClip_KeepsTheNewClipAsNowPlaying()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid first = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;
        Guid second = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;

        await s.Service.ReportFromClientAsync(lobby, new AudioClipPlaybackReport { PlayId = first, Status = AudioClipPlaybackStatus.Stopped, Error = "Cut off by another clip" });

        Assert.AreEqual(second, s.Service.GetNowPlaying(lobby)!.PlayId);
    }

    [TestMethod]
    public async Task Stop_SendsTheCurrentPlayIdToTheKiosk()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid playId = (await s.Service.PlayAsync(Request(s, lobby))).Data!.Single().PlayId!.Value;

        Result<bool> result = await s.Service.StopAsync(lobby, s.Company.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);
        (string method, object?[] args) = s.Sent["conn-Lobby"].Last();
        Assert.AreEqual(ClientHubMethods.StopAudioClip, method);
        Assert.AreEqual(playId, args.Single());
    }

    [TestMethod]
    public async Task Stop_WithNothingKnownPlaying_StopsWhateverIsPlaying()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        await s.Service.StopAsync(lobby, s.Company.Id);

        Assert.AreEqual(Guid.Empty, s.Sent["conn-Lobby"].Single().Args.Single());
    }

    [TestMethod]
    public async Task Stop_RefusesAnotherCompanysKiosk()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);

        Result<bool> result = await s.Service.StopAsync(lobby, s.Company.Id + 1);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, s.Sent.Count);
    }

    private static async Task AddScheduleAsync(Setup s, Location location, bool enabled = true)
    {
        await using ApplicationDbContext ctx = new(s.Options);
        ctx.AudioClipSchedules.Add(new AudioClipSchedule
        {
            Id = Guid.NewGuid(), CompanyId = s.Company.Id, Name = "Closing call", AudioClipId = s.ClipId, LocationId = location.Id,
            Anchor = AudioClipScheduleAnchor.BeforeClosing, OffsetMinutes = 15, DaysOfWeek = "0,1,2,3,4,5,6", IsEnabled = enabled, CreateDate = Now
        });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task Prefetch_SendsTheKioskTheClipsScheduledAtItsLocation()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        await AddScheduleAsync(s, s.Ipswich);

        await s.Service.PrefetchScheduledClipsAsync(lobby, "conn-Lobby");

        (string method, object?[] args) = s.Sent["conn-Lobby"].Single();
        Assert.AreEqual(ClientHubMethods.PrefetchAudioClips, method);
        AudioClipPlayCommand command = ((List<AudioClipPlayCommand>)args.Single()!).Single();
        Assert.AreEqual(s.ClipId, command.ClipId);
        Assert.AreEqual(Guid.Empty, command.PlayId);
    }

    [TestMethod]
    public async Task Prefetch_SendsTheClipsPublishedShowsPlay_OnTheKiosksTheyPlayOn()
    {
        Setup s = await SeedAsync();
        Guid named = await AddKioskAsync(s, "Arena", s.Ipswich);
        Guid showing = await AddKioskAsync(s, "Lobby", s.Ipswich);
        Guid neither = await AddKioskAsync(s, "Bar", s.Ipswich);
        Guid show = Guid.NewGuid();

        SceneCue Cue(Guid? kiosk) => new() { Id = Guid.NewGuid(), Kind = SceneCueKind.Clip, KioskId = kiosk, ItemId = s.ClipId };

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            ctx.ProjectionPrograms.Add(new ProjectionProgram
            {
                Id = show, CompanyId = s.Company.Id, Name = "Welcome", IsActive = true,
                Revisions =
                [
                    new ShowRevision { State = ShowRevisionState.Published, RevisionNumber = 1, Scenes = [new ShowScene { CuesJson = SceneCues.Serialize([Cue(null), Cue(named)]) }] },
                    new ShowRevision { State = ShowRevisionState.Draft, RevisionNumber = 2, Scenes = [new ShowScene { CuesJson = SceneCues.Serialize([Cue(neither)]) }] },
                ],
            });
            ctx.ClientProjectionSettings.Add(new ClientProjectionSettings { Id = Guid.NewGuid(), ClientId = showing, ProjectionProgramId = show, IsActive = true });
            await ctx.SaveChangesAsync();
        }

        await s.Service.PrefetchScheduledClipsAsync(named, "conn-Arena");
        await s.Service.PrefetchScheduledClipsAsync(showing, "conn-Lobby");
        await s.Service.PrefetchScheduledClipsAsync(neither, "conn-Bar");

        CollectionAssert.AreEquivalent(new[] { "conn-Arena", "conn-Lobby" }, s.Sent.Keys.ToArray());
    }

    [TestMethod]
    public async Task Prefetch_SendsNothing_WhenTheCompanyHasAudioClipsSwitchedOff()
    {
        Setup s = await SeedAsync();
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        await AddScheduleAsync(s, s.Ipswich);
        await SwitchOffAudioClipsAsync(s);

        await s.Service.PrefetchScheduledClipsAsync(lobby, "conn-Lobby");

        Assert.AreEqual(0, s.Sent.Count);
    }

    [TestMethod]
    public async Task Prefetch_SendsNothing_ForAnOutdatedKioskOrNoSchedules()
    {
        Setup s = await SeedAsync();
        Guid old = await AddKioskAsync(s, "Old", s.Ipswich, version: "1.0.41");
        Guid norwich = await AddKioskAsync(s, "Bar", s.Norwich);
        await AddScheduleAsync(s, s.Ipswich);
        await AddScheduleAsync(s, s.Norwich, enabled: false);

        await s.Service.PrefetchScheduledClipsAsync(old, "conn-Old");
        await s.Service.PrefetchScheduledClipsAsync(norwich, "conn-Bar");

        Assert.AreEqual(0, s.Sent.Count);
    }

    private static async Task AddPlayClipRuleAsync(Setup s, Guid targetKiosk, Guid clipId, bool enabled = true, int? companyId = null)
    {
        await using ApplicationDbContext ctx = new(s.Options);
        Guid ruleId = Guid.NewGuid();
        ctx.AutomationRules.Add(new AutomationRule
        {
            Id = ruleId,
            CompanyId = companyId ?? s.Company.Id,
            Name = "Two minute warning",
            TriggerClientId = targetKiosk,
            TriggerType = AutomationTriggerType.TimeRemainingBelow,
            TriggerThreshold = 120,
            IsActive = true,
            IsEnabled = enabled,
            CreateDate = Now,
            Actions =
            [
                new AutomationRuleAction
                {
                    Id = Guid.NewGuid(),
                    AutomationRuleId = ruleId,
                    ActionType = Lanyard.Application.Services.AutomationActionTypes.PlayAudioClip,
                    ParametersJson = $$"""{"TargetClientId":"{{targetKiosk}}","AudioClipId":"{{clipId}}"}""",
                    IsActive = true
                }
            ]
        });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task Prefetch_IncludesAClipAnEnabledAutomationRulePlaysOnTheKiosk()
    {
        Setup s = await SeedAsync();
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich);
        await AddPlayClipRuleAsync(s, arena, s.ClipId);

        await s.Service.PrefetchScheduledClipsAsync(arena, "conn-Arena");

        (string method, object?[] args) = s.Sent["conn-Arena"].Single();
        Assert.AreEqual(ClientHubMethods.PrefetchAudioClips, method);
        Assert.AreEqual(s.ClipId, ((List<AudioClipPlayCommand>)args.Single()!).Single().ClipId);
    }

    [TestMethod]
    public async Task Prefetch_LeavesOutRulesThatAreOff_TargetAnotherKiosk_OrBelongToAnotherCompany()
    {
        Setup s = await SeedAsync();
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich);
        Guid lobby = await AddKioskAsync(s, "Lobby", s.Ipswich);
        await AddPlayClipRuleAsync(s, arena, s.ClipId, enabled: false);
        await AddPlayClipRuleAsync(s, lobby, s.ClipId);
        await AddPlayClipRuleAsync(s, arena, s.ClipId, companyId: s.Company.Id + 1000);

        await s.Service.PrefetchScheduledClipsAsync(arena, "conn-Arena");

        Assert.IsFalse(s.Sent.ContainsKey("conn-Arena"));
    }

    [TestMethod]
    public async Task PrefetchForKiosk_SendsOnlyWhenTheKioskIsConnected()
    {
        Setup s = await SeedAsync();
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich);
        Guid offline = await AddKioskAsync(s, "Offline", s.Ipswich, connected: false);
        await AddPlayClipRuleAsync(s, arena, s.ClipId);
        await AddPlayClipRuleAsync(s, offline, s.ClipId);

        await s.Service.PrefetchClipsForKioskAsync(arena);
        await s.Service.PrefetchClipsForKioskAsync(offline);

        Assert.AreEqual(1, s.Sent["conn-Arena"].Count);
        Assert.IsFalse(s.Sent.ContainsKey("conn-Offline"));
    }

    private static Mock<Lanyard.Application.Services.Projection.Bindings.IProjectionBindingResolver> Bindings(string? childName,
        List<Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext>? seen = null)
    {
        Mock<Lanyard.Application.Services.Projection.Bindings.IProjectionBindingResolver> bindings = new();
        bindings.Setup(b => b.ResolveTextAsync(It.IsAny<string>(), It.IsAny<Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext>(), It.IsAny<CancellationToken>()))
            .Callback<string, Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext, CancellationToken>((_, context, _) => seen?.Add(context))
            .ReturnsAsync(childName);
        return bindings;
    }

    private static AudioClipPlayCommand SentCommand(Setup s, string connectionId) =>
        (AudioClipPlayCommand)s.Sent[connectionId].Single(x => x.Method == ClientHubMethods.PlayAudioClip).Args.Single()!;

    [TestMethod]
    public async Task LiveAnnouncement_IsFilledInForANewKiosk_AndSentToBeFetchedWithoutCaching()
    {
        List<Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext> seen = [];
        Setup s = await SeedAsync(bindings: Bindings("Ava", seen), speechText: "{party.child-name}'s party, please come to the arena.");
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich, version: LiveVersions.Minimum);
        Guid trigger = Guid.NewGuid();

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayAsync(new AudioClipPlayRequest(s.ClipId, [arena], s.Company.Id, AudioClipPlaySource.Automation, null, GameClientId: trigger));

        Assert.IsTrue(result.IsSuccess, result.Error);
        AudioClipPlayCommand command = SentCommand(s, "conn-Arena");
        Assert.IsTrue(command.DoNotCache);
        Assert.AreEqual($"audioclips/{s.ClipId}/live/{command.ContentVersion}", command.StreamPath);
        Assert.AreEqual(".wav", command.FileExtension);
        Assert.AreEqual(".mp3", command.FallbackFileExtension, "The stored audio, in case the live one can't be fetched.");
        Assert.IsFalse(string.IsNullOrEmpty(command.FallbackContentVersion));

        Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext context = seen.Single();
        Assert.AreEqual(Lanyard.Application.Services.Projection.Bindings.BindingPurpose.Speech, context.Purpose);
        Assert.AreEqual(trigger, context.GameClientId);
        Assert.AreEqual(arena, context.ClientId);
    }

    [TestMethod]
    public async Task LiveAnnouncement_PlaysItsStoredFallback_WhenAPartHasNothingToSay_OrTheKioskIsTooOld()
    {
        Setup s = await SeedAsync(bindings: Bindings(childName: null), speechText: "{party.child-name}'s party, please come to the arena.");
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich, version: LiveVersions.Minimum);
        Guid old = await AddKioskAsync(s, "Old", s.Ipswich, version: AudioClipFormats.MinimumClientVersion);

        await s.Service.PlayAsync(new AudioClipPlayRequest(s.ClipId, [arena, old], s.Company.Id, AudioClipPlaySource.Manual, null));

        Assert.IsFalse(SentCommand(s, "conn-Arena").DoNotCache);
        Assert.IsFalse(SentCommand(s, "conn-Old").DoNotCache);
        Assert.IsNull(SentCommand(s, "conn-Old").StreamPath);
    }

    [TestMethod]
    public async Task OldKiosk_IsNeverAskedToFillIn_EvenWhenThereIsSomethingToSay()
    {
        Mock<Lanyard.Application.Services.Projection.Bindings.IProjectionBindingResolver> bindings = Bindings("Ava");
        Setup s = await SeedAsync(bindings: bindings, speechText: "{party.child-name}'s party, please come to the arena.");
        Guid old = await AddKioskAsync(s, "Old", s.Ipswich, version: AudioClipFormats.MinimumClientVersion);

        await s.Service.PlayAsync(new AudioClipPlayRequest(s.ClipId, [old], s.Company.Id, AudioClipPlaySource.Manual, null));

        Assert.IsFalse(SentCommand(s, "conn-Old").DoNotCache);
        bindings.Verify(b => b.ResolveTextAsync(It.IsAny<string>(), It.IsAny<Lanyard.Application.Services.Projection.Bindings.ProjectionBindingContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task LiveAnnouncement_IsSentToNewKiosks_RecordedWithItsWords_AndRefusedForOldOnes()
    {
        Setup s = await SeedAsync(bindings: Bindings("unused"));
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich, version: LiveVersions.Minimum);
        Guid old = await AddKioskAsync(s, "Old", s.Ipswich, version: AudioClipFormats.MinimumClientVersion);
        Lanyard.Application.Services.Speech.RenderedSpeech speech = new([1, 2, 3, 4], 2.5, new string('b', 64));

        Result<List<AudioClipKioskOutcome>> result = await s.Service.PlayLiveAsync(
            new LiveAnnouncementRequest([arena, old], s.Company.Id, "user-1", "The blue car has its lights on.", speech));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(AudioClipPlayStatus.Sent, result.Data!.Single(o => o.ClientId == arena).Status);
        Assert.AreEqual(AudioClipPlayStatus.OutdatedKiosk, result.Data!.Single(o => o.ClientId == old).Status);

        AudioClipPlayCommand command = SentCommand(s, "conn-Arena");
        Assert.IsTrue(command.DoNotCache);
        Assert.AreEqual($"audioclips/live/{command.ContentVersion}", command.StreamPath);
        Assert.IsFalse(s.Sent.ContainsKey("conn-Old"));

        await using ApplicationDbContext ctx = new(s.Options);
        List<AudioClipPlay> plays = await ctx.AudioClipPlays.ToListAsync();
        Assert.IsTrue(plays.All(p => p.AudioClipId == null && p.Source == AudioClipPlaySource.Live && p.TriggeredByUserId == "user-1"));
        Assert.IsTrue(plays.All(p => p.AnnouncementText == "The blue car has its lights on."));
    }

    [TestMethod]
    public async Task LiveAnnouncementWords_AreBlankedAfter30Days_ButThePlayStays()
    {
        Setup s = await SeedAsync();
        Guid arena = await AddKioskAsync(s, "Arena", s.Ipswich);

        await using (ApplicationDbContext ctx = new(s.Options))
        {
            ctx.AudioClipPlays.AddRange(
                new AudioClipPlay { Id = Guid.NewGuid(), CompanyId = s.Company.Id, ClientId = arena, Source = AudioClipPlaySource.Live, AnnouncementText = "Old words", RequestedAtUtc = Now.AddDays(-31), Status = AudioClipPlayStatus.Finished },
                new AudioClipPlay { Id = Guid.NewGuid(), CompanyId = s.Company.Id, ClientId = arena, Source = AudioClipPlaySource.Live, AnnouncementText = "Recent words", RequestedAtUtc = Now.AddDays(-2), Status = AudioClipPlayStatus.Finished });
            await ctx.SaveChangesAsync();
        }

        Lanyard.Application.Services.Speech.LiveAnnouncementRetentionHostedService retention = new(
            SchedulingTestHelpers.GetFactory(s.Options), new TestClock(Now), NullLogger<Lanyard.Application.Services.Speech.LiveAnnouncementRetentionHostedService>.Instance);

        Assert.AreEqual(1, await retention.BlankOldWordsAsync(CancellationToken.None));

        await using ApplicationDbContext check = new(s.Options);
        List<AudioClipPlay> plays = await check.AudioClipPlays.OrderBy(p => p.RequestedAtUtc).ToListAsync();
        Assert.AreEqual(2, plays.Count);
        Assert.IsNull(plays[0].AnnouncementText);
        Assert.AreEqual("Recent words", plays[1].AnnouncementText);
    }
}

internal static class LiveVersions
{
    public const string Minimum = Lanyard.Shared.AudioClips.SpeechAnnouncementRules.MinimumLiveClientVersion;
}

