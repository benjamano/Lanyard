using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Projection.Shows;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

// A connected kiosk with two screens. The clock is moved on a step at a time with a check at each, as
// the server does it. It starts from now, as tokens' own expiry goes by the real one.
[TestClass]
public class KioskPageServiceTests
{
    private const int Company = 1;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Log : ILogger<KioskPageService>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add($"{logLevel}: {formatter(state, exception)} {exception}");
            }
        }

        public int Count(string words) => Lines.Count(x => x.Contains(words, StringComparison.Ordinal));
    }

    private sealed class Windows : IKioskWindows
    {
        public List<string> Connected { get; } = ["first"];
        public List<ClientProjectionWindowDTO>? Open { get; set; }
        public List<int> OpenedAgain { get; } = [];
        public Action<int>? OnOpenedAgain { get; set; }

        public IReadOnlyCollection<string> ConnectedIds => Connected;

        public Task<Result<List<ClientProjectionWindowDTO>>> ListAsync(string connectionId, CancellationToken cancellationToken) =>
            Task.FromResult(Open is null ? Result<List<ClientProjectionWindowDTO>>.Fail("Too old.") : Result<List<ClientProjectionWindowDTO>>.Ok(Open));

        public Task<Result<bool>> OpenAgainAsync(Guid clientId, string connectionId, int displayIndex, CancellationToken cancellationToken)
        {
            OpenedAgain.Add(displayIndex);
            OnOpenedAgain?.Invoke(displayIndex);

            return Task.FromResult(Result<bool>.Ok(true));
        }
    }

    private sealed class Kiosk
    {
        private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();
        private readonly Mock<IKioskCredentialService> _credentials = new();

        public Clock Clock { get; } = new();
        public Log Log { get; } = new();
        public Windows Windows { get; } = new();
        public Mock<IProjectionProgramRunnerService> Shows { get; } = new();
        public Mock<IKioskSessionService> SignIns { get; } = new();
        public Mock<ILaserGameStatusStore> Games { get; } = new();
        public DbContextOptions<ApplicationDbContext> Options { get; } = SchedulingTestHelpers.GetInMemoryOptions();
        public Guid Id { get; } = Guid.NewGuid();
        public Guid[] ShowIds { get; } = [Guid.NewGuid(), Guid.NewGuid()];
        public KioskIdentity Enrolment { get; }
        public VideoStreamTokenService Tokens { get; private set; } = default!;
        public KioskEnrolments Enrolments { get; private set; } = default!;
        public KioskPageService Pages { get; private set; } = default!;
        public int LoadedAgain { get; private set; }
        public List<ProjectionRunState> Running { get; } = [];
        public List<string> Given { get; } = [];

        private Kiosk()
        {
            Enrolment = new KioskIdentity(Id, Company, Guid.NewGuid());
            Enrolled(Result<KioskIdentity>.Ok(Enrolment));
            SignIns.Setup(x => x.OnKiosk(It.IsAny<Guid>())).Returns(new List<KioskSession>());
            Shows.Setup(x => x.GetRunningStates()).Returns(() => Running);
            Shows.Setup(x => x.GetRunningState(It.IsAny<Guid>(), It.IsAny<int>()))
                .Returns((Guid client, int display) => Running.FirstOrDefault(x => x.ClientId == client && x.DisplayIndex == display));
            Games.Setup(x => x.GetAllStatuses()).Returns(() => Reported);
            BothOpen();
        }

        public Dictionary<Guid, LaserGameStatusDTO> Reported { get; } = [];

        public LaserGameStatusDTO GameOn(Guid clientId)
        {
            LaserGameStatusDTO? game = new() { Status = GameStatus.InGame, LastUpdateUtc = Clock.Now.UtcDateTime };
            Games.Setup(x => x.TryGetStatus(clientId, out game)).Returns(true);
            Reported[clientId] = game;

            return game;
        }

        public static async Task<Kiosk> CreateAsync()
        {
            Kiosk kiosk = new();
            await using ApplicationDbContext ctx = new(kiosk.Options);
            ctx.Clients.Add(new Client { Id = kiosk.Id, CompanyId = Company, Name = "Arena PC", LocationId = 3, MostRecentConnectionId = "first" });

            for (int display = 0; display < 2; display++)
            {
                ctx.ProjectionPrograms.Add(new ProjectionProgram { Id = kiosk.ShowIds[display], CompanyId = Company, Name = $"Show {display}", IsActive = true });
                ctx.ClientProjectionSettings.Add(new ClientProjectionSettings
                {
                    Id = Guid.NewGuid(), ClientId = kiosk.Id, DisplayIndex = display, ProjectionProgramId = kiosk.ShowIds[display], Width = 1920, Height = 1080, IsActive = true
                });
            }

            ctx.ClientCredentials.Add(new ClientCredential { Id = kiosk.Enrolment.CredentialId, ClientId = kiosk.Id, ActivatedUtc = kiosk.Clock.Now.UtcDateTime });
            await ctx.SaveChangesAsync();
            kiosk.StartServer();

            return kiosk;
        }

        // Nothing in memory, the same keys and database.
        public void StartServer()
        {
            Enrolments = new KioskEnrolments(SchedulingTestHelpers.GetFactory(Options), Clock, NullLogger<KioskEnrolments>.Instance);
            Tokens = new VideoStreamTokenService(_keys, Clock, Enrolments);
            Pages = new KioskPageService(SchedulingTestHelpers.GetFactory(Options), Tokens, _credentials.Object, Enrolments, Windows, Shows.Object, SignIns.Object, Games.Object,
                new KioskPageTimes(), Clock, Log);
        }

        public void Enrolled(Result<KioskIdentity> answer) =>
            _credentials.Setup(x => x.ValidateByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);

        public void BothOpen() => Windows.Open = [.. new[] { 0, 1 }.Select(x =>
            new ClientProjectionWindowDTO { DisplayKey = $"DISPLAY{x}", DisplayIndex = x, ProgramId = ShowIds[x], IsLoaded = true })];

        public string NewToken() => Tokens.IssueViewerToken(Id, Enrolment);

        public KioskOpenPage? OpenPage(int display, string? token) => Pages.Open(Id, display, token, given =>
        {
            Given.Add(given);
            return Task.FromResult(true);
        }, () =>
        {
            LoadedAgain++;
            return Task.FromResult(true);
        });

        // As a kiosk's page does: a new page with the token in the address, and the old one gone.
        public void KeepOpen(int display, string token)
        {
            KioskOpenPage? page = null;
            string address = token;
            page = Pages.Open(Id, display, token, given =>
            {
                Given.Add(given);
                address = given;
                return Task.FromResult(true);
            }, () =>
            {
                LoadedAgain++;
                Pages.Close(page!);
                KeepOpen(display, address);

                return Task.FromResult(true);
            });
            Assert.IsNotNull(page);
        }

        public async Task EndEnrolmentAsync(string reason = "Retired", Guid? renewedAs = null)
        {
            await using ApplicationDbContext ctx = new(Options);

            foreach (ClientCredential old in await ctx.ClientCredentials.Where(x => x.IsActive).ToListAsync())
            {
                (old.IsActive, old.RevokedUtc, old.RevokeReason) = (false, Clock.Now.UtcDateTime, reason);
            }

            if (renewedAs is Guid id)
            {
                ctx.ClientCredentials.Add(new ClientCredential { Id = id, ClientId = Id, ActivatedUtc = Clock.Now.UtcDateTime });
            }

            await ctx.SaveChangesAsync();
            await Enrolments.ChangedAsync(Id);
        }

        public async Task PassAsync(TimeSpan time, TimeSpan? step = null)
        {
            for (DateTimeOffset end = Clock.Now + time; Clock.Now < end;)
            {
                Clock.Now += step ?? TimeSpan.FromMinutes(1);
                await Pages.CheckAsync();
            }
        }

        public async Task ConnectAsAsync(string connectionId)
        {
            await using ApplicationDbContext ctx = new(Options);
            (await ctx.Clients.SingleAsync()).MostRecentConnectionId = connectionId;
            await ctx.SaveChangesAsync();
            Windows.Connected.Clear();
            Windows.Connected.Add(connectionId);
        }

        public ProjectionRunState Playing(int display, bool video = false, bool triggered = false, int sequence = 1) => new()
        {
            RunId = ShowIds[display], ClientId = Id, DisplayIndex = display, ProgramId = ShowIds[display], ProgramName = "Show", CurrentStepIndex = 0,
            StepSequence = sequence, IsPaused = false, IsTemporaryTrigger = triggered,
            Scenes = [new ShowScene { BackgroundKind = video ? SceneBackgroundKind.Video : SceneBackgroundKind.Colour }]
        };
    }

    [TestMethod]
    public async Task APageOpenForMonths_HasATokenThatStillWorksAfterANewServer()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string first = kiosk.NewToken();
        kiosk.KeepOpen(0, first);
        kiosk.KeepOpen(1, kiosk.NewToken());

        await kiosk.PassAsync(TimeSpan.FromDays(40), Hour);

        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, first), "The one it opened with is long done with.");
        Assert.AreEqual(2, kiosk.LoadedAgain, "Once each.");
        Assert.IsTrue(kiosk.Given.Count is >= 76 and <= 80, $"About one a day each, not {kiosk.Given.Count}.");
        Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, kiosk.Given[^1]), "A reload uses the one in the address.");
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);

        kiosk.StartServer();
        Assert.IsNull(kiosk.OpenPage(0, first));
        Assert.IsNotNull(kiosk.OpenPage(0, kiosk.Given[^1]));
    }

    [TestMethod]
    public async Task APageThatClosed_StopsKeepingItsToken()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string token = kiosk.NewToken();
        kiosk.Pages.Close(kiosk.OpenPage(0, token)!);

        await kiosk.PassAsync(TimeSpan.FromHours(25), Hour);
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        Assert.IsEmpty(kiosk.Given);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("made-up")]
    public async Task APageWithNoWorkingToken_IsNeverGivenOne(string? token)
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        Assert.IsNull(kiosk.OpenPage(0, token));
        Assert.IsNull(kiosk.Pages.Open(Guid.NewGuid(), 0, kiosk.NewToken(), _ => throw new AssertFailedException("Given a token."), () => Task.FromResult(true)), "Another kiosk's.");

        string lapsed = kiosk.NewToken();
        kiosk.Clock.Now += TimeSpan.FromHours(25);
        Assert.IsNull(kiosk.OpenPage(0, lapsed));

        await kiosk.PassAsync(TimeSpan.FromDays(3), Hour);
        Assert.IsEmpty(kiosk.Given);
    }

    [TestMethod]
    public async Task APageWithNoWorkingToken_NeverCausesAReopen()
    {
        // Both screens are fine. Pages for them, for one that isn't there and for another kiosk are not.
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.OpenPage(1, kiosk.NewToken());

        foreach (int display in new[] { 0, 1, 2 })
        {
            kiosk.OpenPage(display, null);
            kiosk.OpenPage(display, "made-up");
            kiosk.Pages.Used(kiosk.Id, display);
            kiosk.Pages.Open(Guid.NewGuid(), display, "made-up", _ => Task.FromResult(true), () => Task.FromResult(true));
        }

        await kiosk.PassAsync(TimeSpan.FromHours(6));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task ANewToken_OnlyWhileTheEnrolmentStands()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());

        await kiosk.PassAsync(TimeSpan.FromHours(23), Hour);
        kiosk.Enrolled(Result<KioskIdentity>.Fail("Revoked."));
        await kiosk.PassAsync(TimeSpan.FromHours(4), Hour);
        Assert.IsEmpty(kiosk.Given);

        kiosk.Enrolled(Result<KioskIdentity>.Ok(kiosk.Enrolment with { CompanyId = Company + 1 }));
        await kiosk.PassAsync(Hour, Hour);
        Assert.IsEmpty(kiosk.Given, "It's another company's now.");

        kiosk.Enrolled(Result<KioskIdentity>.Ok(kiosk.Enrolment with { ClientId = Guid.NewGuid() }));
        await kiosk.PassAsync(Hour, Hour);
        Assert.IsEmpty(kiosk.Given, "Another kiosk's enrolment.");

        kiosk.Enrolled(Result<KioskIdentity>.Ok(kiosk.Enrolment));
        await kiosk.PassAsync(Hour, Hour);
        Assert.HasCount(1, kiosk.Given);
    }

    [TestMethod]
    public async Task APageWhoseEnrolmentEnded_StopsAtOnce_AndOpensAgainOnceTheresANewOne()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string token = kiosk.NewToken();
        kiosk.OpenPage(0, token);
        kiosk.OpenPage(1, token);
        await kiosk.PassAsync(TimeSpan.FromDays(3), Hour);

        kiosk.Windows.Connected.Clear();
        await kiosk.EndEnrolmentAsync();
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, kiosk.Given[^1]));
        await kiosk.PassAsync(Hour);
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);

        await kiosk.EndEnrolmentAsync(renewedAs: Guid.NewGuid());
        await kiosk.ConnectAsAsync("second");
        await kiosk.PassAsync(TimeSpan.FromMinutes(30));
        CollectionAssert.AreEquivalent(new[] { 0, 1 }, kiosk.Windows.OpenedAgain.Distinct().ToArray());
    }

    [TestMethod]
    public async Task APageWhoseEnrolmentWasRenewed_IsOpenedAgainUnderTheNewOne_WhileItStillWorks()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string token = kiosk.NewToken();
        kiosk.OpenPage(0, token);
        kiosk.OpenPage(1, token);
        await kiosk.PassAsync(Hour);
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
        Guid renewed = Guid.NewGuid();
        kiosk.Windows.OnOpenedAgain = display => kiosk.OpenPage(display, kiosk.Tokens.IssueViewerToken(kiosk.Id, kiosk.Enrolment with { CredentialId = renewed }));

        await kiosk.EndEnrolmentAsync("Rotated", renewed);
        kiosk.Enrolled(Result<KioskIdentity>.Ok(kiosk.Enrolment with { CredentialId = renewed }));
        LaserGameStatusDTO game = kiosk.GameOn(kiosk.Id);
        game.LastUpdateUtc += TimeSpan.FromHours(3);
        await kiosk.PassAsync(TimeSpan.FromHours(2));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain, "Not during a game.");
        Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));

        game.Status = GameStatus.NotStarted;
        await kiosk.PassAsync(Hour);
        CollectionAssert.AreEquivalent(new[] { 0, 1 }, kiosk.Windows.OpenedAgain);

        await kiosk.PassAsync(TimeSpan.FromHours(23), Hour);
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        CollectionAssert.AreEquivalent(new[] { 0, 1 }, kiosk.Windows.OpenedAgain);
    }

    // Pages from before tokens had the enrolment in them, on a kiosk that was paired again long ago.
    [TestMethod]
    [DataRow("Replaced by a new credential")]
    [DataRow("Rotated")]
    public async Task APageOpenAcrossTheRelease_GoesOnWorking(string howTheOldOneEnded)
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        KioskIdentity now = kiosk.Enrolment with { CredentialId = Guid.NewGuid() };
        await kiosk.EndEnrolmentAsync(howTheOldOneEnded, now.CredentialId);
        kiosk.Enrolled(Result<KioskIdentity>.Ok(now));
        kiosk.Clock.Now += TimeSpan.FromDays(9);
        string token = kiosk.Tokens.IssueViewerToken(kiosk.Id);

        kiosk.Clock.Now += TimeSpan.FromDays(3);
        kiosk.StartServer();
        Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token), "Before anything has been read.");
        await kiosk.Enrolments.RefreshAsync();
        Assert.IsNotNull(kiosk.OpenPage(0, token));
        Assert.IsNotNull(kiosk.OpenPage(1, token));

        await kiosk.PassAsync(TimeSpan.FromDays(17), Hour);
        Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task AKioskEnrolledAnewTwiceInADay_HasItsPagesOpenedAgainEachTime()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        KioskIdentity now = kiosk.Enrolment;
        kiosk.Windows.OnOpenedAgain = display => Assert.IsNotNull(kiosk.OpenPage(display, kiosk.Tokens.IssueViewerToken(kiosk.Id, now)));
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.OpenPage(1, kiosk.NewToken());
        await kiosk.PassAsync(TimeSpan.FromMinutes(20));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);

        for (int time = 1; time <= 3; time++)
        {
            now = now with { CredentialId = Guid.NewGuid() };
            await kiosk.EndEnrolmentAsync(renewedAs: now.CredentialId);
            kiosk.Enrolled(Result<KioskIdentity>.Ok(now));
            await kiosk.PassAsync(TimeSpan.FromMinutes(20));
            Assert.HasCount(time * 2, kiosk.Windows.OpenedAgain);
        }
    }

    [TestMethod]
    public async Task APageThatIsntItsCompanysAnyMore_StopsWorkingADayLater()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string token = kiosk.NewToken();
        kiosk.OpenPage(0, token);
        await kiosk.PassAsync(TimeSpan.FromDays(3), Hour);

        kiosk.Enrolled(Result<KioskIdentity>.Fail("The kiosk's company is not active."));
        await kiosk.PassAsync(TimeSpan.FromHours(25), Hour);
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        Assert.IsFalse(kiosk.Tokens.ValidateViewerToken(kiosk.Id, kiosk.Given[^1]));
    }

    [TestMethod]
    [DataRow("nothing", true)]
    [DataRow("game", false)]
    [DataRow("signed in", false)]
    [DataRow("started show", false)]
    [DataRow("in use", false)]
    public async Task APageOpenForThreeWeeks_IsLoadedAgainAtAQuietMoment(string happening, bool loads)
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        await kiosk.PassAsync(TimeSpan.FromDays(20.9), Hour);
        Assert.AreEqual(0, kiosk.LoadedAgain);

        LaserGameStatusDTO? game = happening == "game" ? kiosk.GameOn(kiosk.Id) : null;

        if (happening == "signed in")
        {
            kiosk.SignIns.Setup(x => x.OnKiosk(kiosk.Id)).Returns(new List<KioskSession> { new(Guid.NewGuid(), new KioskScreenKey(kiosk.Id, 0), Company, 1, "amy", "Amy C.", KioskSignInMethod.Pin, default, default) });
        }
        else if (happening == "started show")
        {
            kiosk.Running.Add(kiosk.Playing(1, triggered: true));
        }

        for (int minute = 0; minute < 5 * 60; minute++)
        {
            game?.LastUpdateUtc = kiosk.Clock.Now.UtcDateTime;

            if (happening == "in use")
            {
                kiosk.Pages.Used(kiosk.Id, 0);
            }

            await kiosk.PassAsync(TimeSpan.FromMinutes(1));

            if (kiosk.LoadedAgain > 0)
            {
                break;
            }
        }

        Assert.AreEqual(loads ? 1 : 0, kiosk.LoadedAgain);
        Assert.DoesNotContain(0, kiosk.Windows.OpenedAgain, "Its window stays open.");
    }

    [TestMethod]
    public async Task PagesDueTogether_AreLoadedAgainOneAtATime()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.KeepOpen(0, kiosk.NewToken());
        kiosk.KeepOpen(1, kiosk.NewToken());
        await kiosk.PassAsync(TimeSpan.FromDays(20.9), Hour);

        for (int minute = 0; kiosk.LoadedAgain < 2; minute++)
        {
            int before = kiosk.LoadedAgain;
            await kiosk.PassAsync(TimeSpan.FromMinutes(1));
            Assert.IsLessThanOrEqualTo(1, kiosk.LoadedAgain - before);
            Assert.IsLessThan(300, minute, "They weren't both loaded.");
        }
    }

    [TestMethod]
    public async Task APageThatDoesntLoadAgain_IsTriedOnceAnHour_AndOpenedAgainWhenItsTokenEnds()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.KeepOpen(1, kiosk.NewToken());

        await kiosk.PassAsync(TimeSpan.FromDays(21), Hour);
        int before = kiosk.LoadedAgain;
        await kiosk.PassAsync(TimeSpan.FromHours(6));
        Assert.IsTrue(kiosk.LoadedAgain - before is >= 5 and <= 8, $"Not {kiosk.LoadedAgain - before} times.");
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);

        await kiosk.PassAsync(TimeSpan.FromDays(10), Hour);
        CollectionAssert.AreEqual(new[] { 0 }, kiosk.Windows.OpenedAgain.Distinct().ToArray());
    }

    [TestMethod]
    public async Task APageThatCantTakeANewToken_IsTriedOnceAnHour()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        int tried = 0;
        kiosk.Pages.Open(kiosk.Id, 0, kiosk.NewToken(), _ =>
        {
            tried++;
            return Task.FromResult(false);
        }, () => Task.FromResult(true));

        await kiosk.PassAsync(TimeSpan.FromHours(23), Hour);
        await kiosk.PassAsync(TimeSpan.FromHours(4));
        Assert.IsTrue(tried is 3 or 4, $"Not {tried} times.");
        Assert.AreEqual(tried, kiosk.Log.Count("Couldn't update the page"));
    }

    [TestMethod]
    public async Task ATokenWithNoEnrolmentInIt_IsKeptWorkingButNotReplaced()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        string token = kiosk.Tokens.IssueViewerToken(kiosk.Id);
        kiosk.OpenPage(0, token);

        await kiosk.PassAsync(TimeSpan.FromDays(20), Hour);
        Assert.IsEmpty(kiosk.Given);
        Assert.AreEqual(0, kiosk.LoadedAgain);
        Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));

        // Nothing newer for it, so the kiosk opens it again before it stops working.
        kiosk.Windows.OnOpenedAgain = _ => Assert.IsTrue(kiosk.Tokens.ValidateViewerToken(kiosk.Id, token));
        kiosk.OpenPage(1, kiosk.NewToken());
        await kiosk.PassAsync(TimeSpan.FromDays(1.5), TimeSpan.FromMinutes(10));
        Assert.Contains(0, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task OnlyTheScreenWithNoWorkingPage_IsOpenedAgain()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.OpenPage(1, null);
        kiosk.Windows.OnOpenedAgain = display => kiosk.OpenPage(display, kiosk.NewToken());

        await kiosk.PassAsync(TimeSpan.FromMinutes(14));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain, "The server has only just started.");

        await kiosk.PassAsync(TimeSpan.FromHours(30));
        CollectionAssert.AreEqual(new[] { 1 }, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task AScreenTheKioskIsNeverSent_DoesNotHoldUpTheOthers()
    {
        // With no size yet, or a deleted show, a screen is left out of what the kiosk is sent.
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());

        await using (ApplicationDbContext ctx = new(kiosk.Options))
        {
            ctx.ClientProjectionSettings.Add(new ClientProjectionSettings { Id = Guid.NewGuid(), ClientId = kiosk.Id, DisplayIndex = 2, ProjectionProgramId = kiosk.ShowIds[0], IsActive = true });
            await ctx.SaveChangesAsync();
        }

        await kiosk.PassAsync(TimeSpan.FromMinutes(20));
        CollectionAssert.AreEqual(new[] { 1 }, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task ItNeverGoesRoundInALoop()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());

        await kiosk.PassAsync(TimeSpan.FromMinutes(16));
        Assert.HasCount(1, kiosk.Windows.OpenedAgain);
        await kiosk.PassAsync(TimeSpan.FromMinutes(55));
        Assert.HasCount(1, kiosk.Windows.OpenedAgain);
        await kiosk.PassAsync(TimeSpan.FromMinutes(10));
        Assert.HasCount(2, kiosk.Windows.OpenedAgain);
        await kiosk.PassAsync(TimeSpan.FromHours(23));
        Assert.HasCount(2, kiosk.Windows.OpenedAgain);
        await kiosk.PassAsync(TimeSpan.FromHours(2));
        Assert.HasCount(3, kiosk.Windows.OpenedAgain);
        Assert.AreEqual(1, kiosk.Log.Count("opened again 2 times"));
    }

    [TestMethod]
    [DataRow("signed in")]
    [DataRow("game")]
    [DataRow("triggered here")]
    [DataRow("triggered on the other screen")]
    [DataRow("other show open")]
    [DataRow("playing offline")]
    [DataRow("old app")]
    [DataRow("a screen missing")]
    [DataRow("dropping out")]
    public async Task ItWaits(string why)
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        Action over = kiosk.BothOpen;

        switch (why)
        {
            case "signed in":
                List<KioskSession> signedIn =
                    [new(Guid.NewGuid(), new KioskScreenKey(kiosk.Id, 1), Company, 1, "amy", "Amy C.", KioskSignInMethod.Pin, default, default)];
                kiosk.SignIns.Setup(x => x.OnKiosk(kiosk.Id)).Returns(signedIn);
                over = signedIn.Clear;
                break;
            case "game":
                LaserGameStatusDTO game = kiosk.GameOn(kiosk.Id);
                game.LastUpdateUtc += Hour;
                over = () => game.Status = GameStatus.NotStarted;
                break;
            case "triggered here":
            case "triggered on the other screen":
                kiosk.Running.Add(kiosk.Playing(why == "triggered here" ? 1 : 0, triggered: true));
                over = kiosk.Running.Clear;
                break;
            case "other show open":
                kiosk.Windows.Open![0].ProgramId = Guid.NewGuid();
                break;
            case "playing offline":
                kiosk.Windows.Open![1].IsOffline = true;
                break;
            case "old app":
                kiosk.Windows.Open = null;
                break;
            case "a screen missing":
                kiosk.Windows.Open!.RemoveAt(0);
                break;
        }

        for (int i = 0; i < 40; i++)
        {
            if (why == "dropping out")
            {
                await kiosk.ConnectAsAsync($"connection {i}");
            }

            await kiosk.PassAsync(TimeSpan.FromMinutes(3));
        }

        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
        over();

        for (int i = 0; i < 61 && kiosk.Windows.OpenedAgain.Count == 0; i++)
        {
            await kiosk.PassAsync(TimeSpan.FromMinutes(1));
        }

        CollectionAssert.AreEqual(new[] { 1 }, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    [DataRow(3, false)]
    [DataRow(4, true)]
    public async Task AGameOnAnotherKiosk_PutsItOff_AtTheSameLocation(int location, bool opens)
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        Guid laserPc = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(kiosk.Options))
        {
            ctx.Clients.Add(new Client { Id = laserPc, CompanyId = Company, Name = "Laser PC", LocationId = location });
            await ctx.SaveChangesAsync();
        }

        kiosk.GameOn(laserPc);
        await kiosk.PassAsync(TimeSpan.FromMinutes(40));
        Assert.HasCount(opens ? 1 : 0, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task AGameWhoseEndWasNeverSeen_DoesNotPutItOffForGood()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.GameOn(kiosk.Id);

        await kiosk.PassAsync(TimeSpan.FromMinutes(110));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
        await kiosk.PassAsync(TimeSpan.FromMinutes(20));
        Assert.HasCount(1, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task AVideoThatBeganDuringSomethingElse_IsLeftToEndToo()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.Running.Add(kiosk.Playing(1, video: true, sequence: 5));
        await kiosk.PassAsync(TimeSpan.FromMinutes(20));

        LaserGameStatusDTO game = kiosk.GameOn(kiosk.Id);
        await kiosk.PassAsync(TimeSpan.FromMinutes(3));
        kiosk.Running[0] = kiosk.Playing(1, video: true, sequence: 9);
        await kiosk.PassAsync(TimeSpan.FromMinutes(3));
        game.Status = GameStatus.NotStarted;

        await kiosk.PassAsync(TimeSpan.FromMinutes(5));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task WhyAScreenIsLeftAsItIs_IsSaidOnce()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.Windows.Open!.RemoveAt(0);

        await kiosk.PassAsync(TimeSpan.FromHours(2));
        Assert.AreEqual(1, kiosk.Log.Count("screen 1 has no page with a working token, and is left as it is"));
    }

    [TestMethod]
    public async Task TouchingTheScreen_PutsItOff_ButNotForGood()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());

        async Task TouchAsync(int minutes)
        {
            for (int i = 0; i < minutes; i += 4)
            {
                kiosk.Pages.Used(kiosk.Id, 1);
                await kiosk.PassAsync(TimeSpan.FromMinutes(4));
            }
        }

        await kiosk.PassAsync(TimeSpan.FromMinutes(10));
        await TouchAsync(11 * 60);
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);
        await TouchAsync(2 * 60);
        Assert.HasCount(1, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task AVideo_IsLeftToEnd_AndItOpensAsTheNextSceneStarts()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        kiosk.Running.Add(kiosk.Playing(1, video: true, sequence: 7));
        await kiosk.PassAsync(TimeSpan.FromMinutes(30));
        Assert.IsEmpty(kiosk.Windows.OpenedAgain);

        kiosk.Running[0] = kiosk.Playing(1, video: true, sequence: 8);
        kiosk.Shows.Raise(x => x.OnProgramStepAdvanced += null, kiosk.Id, 1, 0);

        for (int i = 0; i < 250 && kiosk.Windows.OpenedAgain.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        CollectionAssert.AreEqual(new[] { 1 }, kiosk.Windows.OpenedAgain);
    }

    [TestMethod]
    public async Task NoTokenIsEverLogged()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        List<string> tokens = [kiosk.NewToken()];
        kiosk.Pages.Open(kiosk.Id, 0, tokens[0], x =>
        {
            tokens.Add(x);
            throw new InvalidOperationException($"/kiosk/1/2?token={x}");
        }, () => Task.FromResult(true));

        await kiosk.PassAsync(TimeSpan.FromDays(2), Hour);

        Assert.IsGreaterThan(1, tokens.Count);
        Assert.IsGreaterThan(0, kiosk.Log.Count("Couldn't update the page"));
        Assert.AreEqual(0, kiosk.Log.Count("token="));
        Assert.IsFalse(tokens.Any(x => kiosk.Log.Count(x) > 0));
    }

    [TestMethod]
    public async Task ItSaysWhichScreensHaveAWorkingPage()
    {
        Kiosk kiosk = await Kiosk.CreateAsync();
        kiosk.OpenPage(0, kiosk.NewToken());
        await kiosk.PassAsync(TimeSpan.FromMinutes(20));

        Assert.AreEqual(1, kiosk.Log.Count("1 of 2 screens"));
        Assert.AreEqual(1, kiosk.Log.Count("screen 0 has a page with a working token"));
        Assert.AreEqual(1, kiosk.Log.Count("screen 1 has a page open with no working token"));
    }
}
