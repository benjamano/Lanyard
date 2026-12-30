using System.Diagnostics;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// A kiosk's page has a token for the things only the kiosk itself may do, such as saving the notes on
// this dashboard. Weeks are moved past the tokens, and only them: the kiosk and the rest of the server
// are on the real time.
[TestClass]
[TestCategory(Category)]
public class PageRenewalScenario : VirtualKioskScenario
{
    private const string PageOpened = "Starting projection program";

    private readonly TokenClock _clock = new();
    private bool _holdBack;
    private int _given;

    private sealed class TokenClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed class Tokens(VideoStreamTokenService tokens, PageRenewalScenario scenario) : IVideoStreamTokenService
    {
        public string IssuePublisherToken(Guid clientId) => tokens.IssuePublisherToken(clientId);
        public bool ValidatePublisherToken(Guid clientId, string? token) => tokens.ValidatePublisherToken(clientId, token);
        public bool ValidateViewerToken(Guid clientId, string? token) => tokens.ValidateViewerToken(clientId, token);
        public ViewerTokenDetails? ReadViewerToken(Guid clientId, string? token) => tokens.ReadViewerToken(clientId, token);

        public string IssueViewerToken(Guid clientId, KioskIdentity? enrolment = null)
        {
            if (scenario._holdBack)
            {
                return string.Empty;
            }

            Interlocked.Increment(ref scenario._given);

            return tokens.IssueViewerToken(clientId, enrolment);
        }
    }

    private protected override void ChangeServices(IServiceCollection services)
    {
        services.RemoveAll<IVideoStreamTokenService>();
        services.AddSingleton<IVideoStreamTokenService>(x => new Tokens(new VideoStreamTokenService(x.GetRequiredService<IDataProtectionProvider>(), _clock, x.GetRequiredService<IKioskEnrolments>()), this));

        TimeSpan soon = TimeSpan.FromSeconds(5);
        services.RemoveAll<KioskPageTimes>();
        services.AddSingleton(new KioskPageTimes { ServerStart = soon, MissingFor = TimeSpan.FromSeconds(10), NotUsedFor = soon, CheckEvery = TimeSpan.FromSeconds(1) });
    }

    [TestMethod(DisplayName = "Page opened without a token: the kiosk opens it again by itself, once")]
    public Task OpenedWithoutOne() => RunAsync(async () =>
    {
        _holdBack = true;
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid notesId = await ShowNotesAsync(clientId);
        _holdBack = false;

        await SeeItOpenAgainAsync(kiosk);
        await SaveTheNotesAsync(notesId, "The notes saved, after the page opened again");

        int opened = kiosk.Output.Count;
        await Task.Delay(TimeSpan.FromSeconds(30));
        Assert.IsFalse(kiosk.Output.Contains(PageOpened, opened), "The page opened again although it was working.");
    });

    [TestMethod(DisplayName = "Page whose token lapsed: it waits for a show somebody started, then opens again")]
    public Task Lapsed() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid notesId = await ShowNotesAsync(clientId);
        Guid showId = await SaveShowAsync(new TestScene(SKColors.Teal, "Briefing", TimeSpan.FromMinutes(5)));

        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().TriggerProjectionProgramOnClientAsync(clientId, showId, 0)), "Starting the briefing");
        await SeeAsync(SKColors.Teal, "The show somebody started");
        _clock.Ahead += TimeSpan.FromHours(25);

        await Task.Delay(TimeSpan.FromSeconds(30));
        await SeeAsync(SKColors.Teal, "Half a minute later: still the show");

        // The page the kiosk goes back to is a new one, with a token. A day later that one has lapsed too.
        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().CloseTemporaryProjectionWindowOnClientAsync(clientId, 0)), "Stopping the briefing");
        await SeeTheNotesAsync();
        _clock.Ahead += TimeSpan.FromHours(25);

        await SeeItOpenAgainAsync(kiosk);
        await SaveTheNotesAsync(notesId, "The notes saved, after the page opened again");
    });

    [TestMethod(DisplayName = "Page open for over a month: it still works after a new server, without opening again")]
    public Task OpenForAMonth() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid notesId = await ShowNotesAsync(clientId);
        int opened = kiosk.Output.Count;

        // The page loads itself again after three weeks, in the kiosk's own window.
        List<double> blinks = [];

        // Under a day at a time, as a page that's on screen uses its token all the while.
        for (int i = 0; i < 40; i++)
        {
            _clock.Ahead += TimeSpan.FromHours(20);
            await WatchAsync(TimeSpan.FromSeconds(3), blinks);
        }

        Note($"Not all of the dashboard was on the screen {blinks.Count} times, for {string.Join(", ", blinks.Select(x => $"{x:0.0}"))} seconds.");
        Note($"{_given} tokens were given out over {_clock.Ahead.TotalDays:0} days.");
        await ReleaseNewServerAsync(away: TimeSpan.FromSeconds(10));
        await WaitUntilConnectedAsync(clientId);
        await WaitUntilAsync("the page to come back on the new server", TimeSpan.FromSeconds(60),
            () => Task.FromResult(Server.Services.GetRequiredService<IProjectionProgramRunnerService>().GetRunningState(clientId, 0) is not null));

        await SaveTheNotesAsync(notesId, "The notes saved on the new server");
        await Task.Delay(TimeSpan.FromSeconds(20));
        Assert.IsFalse(kiosk.Output.Contains(PageOpened, opened), "The kiosk had to open its page again.");
    });

    [TestMethod(DisplayName = "Kiosk given a new credential: it opens its page again under that one")]
    public Task CredentialRenewed() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        Guid notesId = await ShowNotesAsync(clientId);

        Require(await Server.AsAdminAsync(services => services.GetRequiredService<IKioskSecurityService>().RotateAsync(clientId)), "Giving the kiosk a new credential");

        await SeeItOpenAgainAsync(kiosk);
        await WaitUntilConnectedAsync(clientId);

        // Past the day the old one's page had left. The new one goes on.
        for (int i = 0; i < 2; i++)
        {
            _clock.Ahead += TimeSpan.FromHours(20);
            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        int opened = kiosk.Output.Count;
        await SaveTheNotesAsync(notesId, "The notes saved, under the new credential");
        await Task.Delay(TimeSpan.FromSeconds(20));
        Assert.IsFalse(kiosk.Output.Contains(PageOpened, opened), "The page opened again although it was working.");
    });

    // Notes how long each time the dashboard wasn't all there lasted.
    private static async Task WatchAsync(TimeSpan time, List<double> blinks)
    {
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan? gone = null;

        while (clock.Elapsed < time || gone is not null)
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            bool drawn = screen.ShareOf(SKColors.White) is > 0.6 and < 0.998;
            Assert.IsNull(Desktop.InFrontOf(KioskProfile.ClientProcessName), "What's behind the kiosk could be seen.");

            if (!drawn)
            {
                gone ??= clock.Elapsed;
                Assert.IsLessThan(30, (clock.Elapsed - gone.Value).TotalSeconds, "The dashboard didn't come back.");
            }
            else if (gone is not null)
            {
                blinks.Add((clock.Elapsed - gone.Value).TotalSeconds);
                gone = null;
            }

            await Task.Delay(50);
        }
    }

    private async Task<Guid> ShowNotesAsync(Guid clientId)
    {
        TextAreaWidget notes = new() { Id = Guid.NewGuid(), GridX = 0, GridY = 0, GridW = 12, GridH = 6, Content = "<p>Ghost is away for repair</p>", EditableOnKiosk = true, KioskAutoSave = true };
        await ShowDashboardAsync(clientId, notes);
        await SeeTheNotesAsync();

        return notes.Id;
    }

    private static Task SeeTheNotesAsync() =>
        WaitUntilAsync("the notes, with nothing in front of them", TimeSpan.FromSeconds(60), () => Task.FromResult(WidgetDashboardScenario.IsShowingTheWidgets()));

    // Watches the screen from before the page closes until the new one is drawn. What there is to see in
    // between is what a customer would.
    private async Task SeeItOpenAgainAsync(KioskProcess kiosk)
    {
        int soFar = kiosk.Output.Count;
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan? gone = null;
        TimeSpan? back = null;
        TimeSpan behindSeen = TimeSpan.Zero;
        TimeSpan last = TimeSpan.Zero;
        string? behind = null;

        while (back is null)
        {
            using DesktopScreenshot screen = Desktop.TakeScreenshot();
            OpenWindow? inFront = Desktop.InFrontOf(KioskProfile.ClientProcessName);
            bool drawn = inFront is null && screen.ShareOf(SKColors.White) is > 0.6 and < 0.998;
            TimeSpan now = clock.Elapsed;

            if (inFront is not null)
            {
                behindSeen += now - last;

                if (behind is null)
                {
                    behind = NameOf(inFront);
                    KeepPicture(screen, "While the page was closed");
                }
            }

            if (!drawn)
            {
                gone ??= last;
            }
            else if (gone is not null && kiosk.Output.Contains(PageOpened, soFar))
            {
                back = now;
            }

            last = now;

            if (now > TimeSpan.FromSeconds(90))
            {
                throw new VirtualKioskException("Waited 90 seconds for the kiosk to open its page again.");
            }

            await Task.Delay(50);
        }

        Note($"The dashboard was off the screen for {(back.Value - gone!.Value).TotalSeconds:0.0} seconds as its page opened again.");
        Note(behind is null ? "Nothing behind the kiosk could be seen." : $"What's behind the kiosk ({behind}) could be seen for about {behindSeen.TotalSeconds:0.0} seconds of that.");
    }

    // Presses the button that adds a line to the notes, which only saves with a token that works.
    private async Task SaveTheNotesAsync(Guid notesId, string caption)
    {
        await SeeTheNotesAsync();
        await Task.Delay(TimeSpan.FromSeconds(8));
        Desktop.Click(201, 26);

        await WaitUntilAsync("the notes to be saved with the line in them", TimeSpan.FromSeconds(20), async () =>
        {
            await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
            string? saved = (await db.Set<DashboardWidget>().OfType<TextAreaWidget>().AsNoTracking().SingleAsync(x => x.Id == notesId)).Content;

            return saved?.Contains("<hr") == true;
        });

        using DesktopScreenshot after = Desktop.TakeScreenshot();
        KeepPicture(after, caption);
    }
}
