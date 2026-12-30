using System.Collections.Concurrent;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <inheritdoc cref="IKioskPageService"/>
public class KioskPageService : IKioskPageService
{
    private static readonly TimeSpan ShowTokenWithin = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SummaryEvery = TimeSpan.FromDays(1);

    private readonly ISystemDbContextFactory _factory;
    private readonly IVideoStreamTokenService _tokens;
    private readonly IKioskCredentialService _credentials;
    private readonly IKioskEnrolments _enrolments;
    private readonly IKioskWindows _windows;
    private readonly IProjectionProgramRunnerService _shows;
    private readonly IKioskSessionService _signIns;
    private readonly ILaserGameStatusStore _games;
    private readonly KioskPageTimes _times;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KioskPageService> _logger;
    private readonly DateTime _startedUtc;

    private readonly ConcurrentDictionary<KioskOpenPage, bool> _pages = new();
    private readonly ConcurrentDictionary<KioskScreenKey, DateTime> _usedUtc = new();

    // Screens held up only by a video, and the scene it's in. Read as each scene starts.
    private readonly ConcurrentDictionary<KioskScreenKey, VideoWait> _videoWaits = new();

    // Everything below is only touched by the one check running at a time.
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Dictionary<Guid, (string ConnectionId, DateTime SinceUtc)> _connections = [];
    private readonly Dictionary<KioskScreenKey, Missing> _missing = [];
    private readonly Dictionary<KioskScreenKey, Tries> _tries = [];
    private readonly Dictionary<KioskScreenKey, bool> _saidWorking = [];
    private DateTime _nextSummaryUtc;

    private sealed record VideoWait(Guid RunId, int Sequence, DateTime SinceUtc);

    private sealed class Missing
    {
        public required DateTime SinceUtc { get; init; }
        public DateTime NextLookUtc { get; set; }
        public bool SaidWhy { get; set; }
    }

    private sealed record Tries(int Count, DateTime LastUtc);

    private sealed record Screen(KioskScreenKey Key, string? ConnectionId, Guid ShowId);

    public KioskPageService(
        ISystemDbContextFactory factory,
        IVideoStreamTokenService tokens,
        IKioskCredentialService credentials,
        IKioskEnrolments enrolments,
        IKioskWindows windows,
        IProjectionProgramRunnerService shows,
        IKioskSessionService signIns,
        ILaserGameStatusStore games,
        KioskPageTimes times,
        TimeProvider timeProvider,
        ILogger<KioskPageService> logger)
    {
        _factory = factory;
        _tokens = tokens;
        _credentials = credentials;
        _enrolments = enrolments;
        _windows = windows;
        _shows = shows;
        _signIns = signIns;
        _games = games;
        _times = times;
        _timeProvider = timeProvider;
        _logger = logger;
        _startedUtc = Now;
        _nextSummaryUtc = _startedUtc + times.ServerStart + times.MissingFor;

        // Both are singletons, so this never needs undoing.
        shows.OnProgramStepAdvanced += OnSceneStarted;
    }

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    public KioskOpenPage? Open(Guid clientId, int displayIndex, string? viewerToken, Func<string, Task<bool>> showToken, Func<Task<bool>> loadAgain)
    {
        if (_tokens.ReadViewerToken(clientId, viewerToken) is not ViewerTokenDetails details)
        {
            return null;
        }

        KioskOpenPage page = new(new KioskScreenKey(clientId, displayIndex), viewerToken!, details.CredentialId, details.CompanyId, Now - details.Age, showToken, loadAgain);
        _pages[page] = true;

        return page;
    }

    public void Close(KioskOpenPage page)
    {
        if (_pages.TryRemove(page, out _) && page.DueUtc is not null)
        {
            _usedUtc.TryRemove(page.Screen, out _);
            _videoWaits.TryRemove(page.Screen, out _);
        }
    }

    public void Used(Guid clientId, int displayIndex)
    {
        KioskScreenKey screen = new(clientId, displayIndex);

        // Anybody can say this about any id, so only screens already being looked at are kept.
        if (_usedUtc.ContainsKey(screen))
        {
            _usedUtc[screen] = Now;
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        await _checking.WaitAsync(cancellationToken);

        try
        {
            await KeepTokensAsync(cancellationToken);
            await CheckScreensAsync(cancellationToken);
        }
        finally
        {
            _checking.Release();
        }
    }

    private async Task KeepTokensAsync(CancellationToken cancellationToken)
    {
        foreach (KioskOpenPage page in _pages.Keys)
        {
            KioskIdentity? enrolment = null;
            page.Kept = false;

            switch (_enrolments.Look(page.Screen.ClientId, page.CredentialId, page.GivenUtc))
            {
                case KioskEnrolmentStanding.Unknown:
                    continue;

                // The kiosk opens the page again under the enrolment it has now, if it has one.
                case KioskEnrolmentStanding.Renewed or KioskEnrolmentStanding.Ended:
                    Close(page);
                    // Nothing was wrong with how it opened before.
                    _tries.Remove(page.Screen);
                    continue;
            }

            // Only while it's still the same company's. Otherwise its token isn't used, so it stops working
            // a day later, as it would with no page open. Not closed here: the check also fails when the
            // database can't be reached.
            if (page.CredentialId is Guid credentialId)
            {
                enrolment = (await _credentials.ValidateByIdAsync(credentialId, cancellationToken)).Data;

                if (enrolment is null || enrolment.ClientId != page.Screen.ClientId || enrolment.CompanyId != page.CompanyId)
                {
                    continue;
                }
            }

            if (!_tokens.ValidateViewerToken(page.Screen.ClientId, page.Token))
            {
                Close(page);
                continue;
            }

            page.Kept = true;

            // The one in the address too. It isn't used until the page next loads, and would lapse before then.
            ViewerTokenDetails? address = _tokens.ReadViewerToken(page.Screen.ClientId, page.AddressToken);

            if (enrolment is not null && (address is null || address.Age >= _times.NewTokenAfter) && Now >= page.NextTokenUtc)
            {
                await RenewAsync(page, enrolment, cancellationToken);
            }

            // Nothing newer to load again with, so the kiosk opens it again instead, while this one still works.
            if (_tokens.ReadViewerToken(page.Screen.ClientId, page.AddressToken)?.Age >= _times.LoadAgainAfter)
            {
                Close(page);
            }
        }
    }

    private async Task RenewAsync(KioskOpenPage page, KioskIdentity enrolment, CancellationToken cancellationToken)
    {
        string token = _tokens.IssueViewerToken(page.Screen.ClientId, enrolment);
        string problem;

        try
        {
            if (await page.ShowToken(token).WaitAsync(ShowTokenWithin, cancellationToken))
            {
                page.AddressToken = token;
                return;
            }

            problem = "its script isn't running";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Never the exception's own words, which could have the address in them.
            problem = ex.GetType().Name;
        }

        page.NextTokenUtc = Now + _times.NextTokenTryAfter;
        _logger.LogWarning("Couldn't update the page on kiosk {ClientId} screen {DisplayIndex} ({Problem})", page.Screen.ClientId, page.Screen.DisplayIndex, problem);
    }

    private async Task CheckScreensAsync(CancellationToken cancellationToken)
    {
        if (Now - _startedUtc < _times.ServerStart)
        {
            return;
        }

        List<Screen> screens = await LoadScreensAsync(cancellationToken);
        RememberConnections(screens);
        HashSet<KioskScreenKey> working = [.. _pages.Keys.Select(x => x.Screen)];

        foreach (KioskScreenKey gone in _missing.Keys.Where(x => working.Contains(x) || !screens.Any(s => s.Key == x)).ToList())
        {
            StopLookingAt(gone);
        }

        foreach (Screen screen in screens)
        {
            if (working.Contains(screen.Key))
            {
                Say(screen.Key, working: true);

                if (_tries.TryGetValue(screen.Key, out Tries? tries) && Now - tries.LastUtc >= _times.LaterTriesAfter)
                {
                    _tries.Remove(screen.Key);
                }

                continue;
            }

            if (!_missing.TryGetValue(screen.Key, out Missing? missing))
            {
                _missing[screen.Key] = missing = new Missing { SinceUtc = Now };
                _usedUtc[screen.Key] = DateTime.MinValue;
            }

            if (Now - missing.SinceUtc >= _times.MissingFor
                && Now - _connections[screen.Key.ClientId].SinceUtc >= _times.MissingFor
                && Now >= missing.NextLookUtc)
            {
                await LookAtAsync(screen, missing, screens, working, cancellationToken);
            }
        }

        // One of a kiosk's screens at a time.
        HashSet<Guid> loading = [];

        foreach (KioskOpenPage page in _pages.Keys)
        {
            if (!loading.Contains(page.Screen.ClientId) && await LoadAgainIfOldAsync(page, cancellationToken))
            {
                loading.Add(page.Screen.ClientId);
            }
        }

        if (Now >= _nextSummaryUtc)
        {
            _nextSummaryUtc = Now + SummaryEvery;
            _logger.LogInformation("{Working} of {Screens} screens on connected kiosks have a page with a working token", screens.Count(x => working.Contains(x.Key)), screens.Count);
        }
    }

    // Everything on a page goes on using the token it opened with, which only lasts so long. The kiosk's
    // window stays open all the while. Says whether it was told to.
    private async Task<bool> LoadAgainIfOldAsync(KioskOpenPage page, CancellationToken cancellationToken)
    {
        if (!page.Kept
            || page.AddressToken == page.Token
            || Now < page.NextLoadUtc
            || _tokens.ReadViewerToken(page.Screen.ClientId, page.Token) is not ViewerTokenDetails details
            || details.Age < _times.LoadAgainAfter
            || !_tokens.ValidateViewerToken(page.Screen.ClientId, page.AddressToken))
        {
            return false;
        }

        if (page.DueUtc is not DateTime due)
        {
            page.DueUtc = due = Now;
        }

        _usedUtc.TryAdd(page.Screen, DateTime.MinValue);

        if (Now - due < _times.NotUsedFor || ShouldWait(page.Screen, due, await IsGameOnAsync(page.Screen.ClientId, cancellationToken)))
        {
            return false;
        }

        _videoWaits.TryRemove(page.Screen, out _);
        page.NextLoadUtc = Now + _times.NextTokenTryAfter;

        string problem;

        try
        {
            if (await page.LoadAgain().WaitAsync(ShowTokenWithin, cancellationToken))
            {
                _logger.LogInformation("Loaded the page on kiosk {ClientId} screen {DisplayIndex} again, as it had been open for {Days} days", page.Screen.ClientId, page.Screen.DisplayIndex, (int)details.Age.TotalDays);
                return true;
            }

            problem = "its script isn't running";
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Never the exception's own words, which could have the address in them.
            problem = ex.GetType().Name;
        }

        _logger.LogWarning("Couldn't load the page on kiosk {ClientId} screen {DisplayIndex} again ({Problem})", page.Screen.ClientId, page.Screen.DisplayIndex, problem);

        return true;
    }

    // Every screen with a show, on a kiosk connected right now.
    private async Task<List<Screen>> LoadScreensAsync(CancellationToken cancellationToken)
    {
        List<string> connected = [.. _windows.ConnectedIds];

        if (connected.Count == 0)
        {
            return [];
        }

        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

        return await ctx.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("Screens with a show on every connected kiosk, to check each has a page that works")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.Width != null && x.Height != null && x.ProjectionProgram!.IsActive && x.Client!.MostRecentConnectionId != null && connected.Contains(x.Client.MostRecentConnectionId))
            .Select(x => new Screen(new KioskScreenKey(x.ClientId, x.DisplayIndex), x.Client!.MostRecentConnectionId, x.ProjectionProgramId))
            .ToListAsync(cancellationToken);
    }

    private void RememberConnections(List<Screen> screens)
    {
        Dictionary<Guid, string> now = screens.GroupBy(x => x.Key.ClientId).ToDictionary(x => x.Key, x => x.First().ConnectionId!);

        foreach (Guid gone in _connections.Keys.Where(x => !now.ContainsKey(x)).ToList())
        {
            _connections.Remove(gone);
        }

        foreach ((Guid clientId, string connectionId) in now)
        {
            if (!_connections.TryGetValue(clientId, out (string ConnectionId, DateTime SinceUtc) known) || known.ConnectionId != connectionId)
            {
                _connections[clientId] = (connectionId, Now);
            }
        }
    }

    private async Task LookAtAsync(Screen screen, Missing missing, List<Screen> screens, HashSet<KioskScreenKey> working, CancellationToken cancellationToken)
    {
        KioskScreenKey key = screen.Key;

        if (_tries.TryGetValue(key, out Tries? tries) && Now - tries.LastUtc < (tries.Count == 1 ? _times.SecondTryAfter : _times.LaterTriesAfter))
        {
            if (tries.Count >= 2)
            {
                _logger.LogWarning("Kiosk {ClientId} screen {DisplayIndex} was opened again {Count} times and still has no page with a working token. Trying again in a day", key.ClientId, key.DisplayIndex, tries.Count);
            }

            missing.NextLookUtc = tries.LastUtc + (tries.Count == 1 ? _times.SecondTryAfter : _times.LaterTriesAfter);
            return;
        }

        Result<List<ClientProjectionWindowDTO>> asked = await _windows.ListAsync(screen.ConnectionId!, cancellationToken);

        if (!asked.IsSuccess || asked.Data is not List<ClientProjectionWindowDTO> windows)
        {
            LeaveFor(_times.SecondTryAfter, key, missing, asked.Error ?? "It didn't say what it has open.");
            return;
        }

        List<Screen> ofKiosk = [.. screens.Where(x => x.Key.ClientId == key.ClientId)];

        // Sending a kiosk its shows ends one that's been put on for now, on any of its screens. And a
        // display number the kiosk has no screen for plays on its first, so whose page is whose isn't sure.
        if (!windows.Any(x => x.DisplayIndex == key.DisplayIndex)
            || windows.Any(x => x.IsOffline || !x.IsLoaded || !ofKiosk.Any(s => s.Key.DisplayIndex == x.DisplayIndex && s.ShowId == x.ProgramId))
            || ofKiosk.Any(x => !windows.Any(w => w.DisplayIndex == x.Key.DisplayIndex))
            || _pages.Keys.Any(x => x.Screen.ClientId == key.ClientId && !windows.Any(w => w.DisplayIndex == x.Screen.DisplayIndex)))
        {
            LeaveFor(_times.MissingFor, key, missing, "What the kiosk has open isn't what it's set to show.");
            return;
        }

        Say(key, working: false);

        if (ShouldWait(key, missing.SinceUtc, await IsGameOnAsync(key.ClientId, cancellationToken)) || _windows.ConnectedIds.Contains(screen.ConnectionId!) == false)
        {
            return;
        }

        _videoWaits.TryRemove(key, out _);

        Result<bool> opened = await _windows.OpenAgainAsync(key.ClientId, screen.ConnectionId!, key.DisplayIndex, cancellationToken);

        if (!opened.IsSuccess)
        {
            LeaveFor(_times.SecondTryAfter, key, missing, opened.Error ?? "It couldn't be opened again.");
            return;
        }

        int count = (tries?.Count ?? 0) + 1;
        _tries[key] = new Tries(count, Now);

        // Starts over, so the new page has as long to appear as the old one had.
        StopLookingAt(key);
        _logger.LogInformation("Opened kiosk {ClientId} screen {DisplayIndex} again, as its page had no working token (try {Count})", key.ClientId, key.DisplayIndex, count);
    }

    // Looked at again later, with the reason said once.
    private void LeaveFor(TimeSpan time, KioskScreenKey key, Missing missing, string why)
    {
        missing.NextLookUtc = Now + time;

        if (!missing.SaidWhy)
        {
            missing.SaidWhy = true;
            _logger.LogInformation("Kiosk {ClientId} screen {DisplayIndex} has no page with a working token, and is left as it is: {Reason}", key.ClientId, key.DisplayIndex, why);
        }
    }

    // On any kiosk at the same location: a scoreboard is often on a different one from the laser box.
    private async Task<bool> IsGameOnAsync(Guid clientId, CancellationToken cancellationToken)
    {
        List<Guid> playing = _games.Playing(Now);

        if (playing.Count == 0 || playing.Contains(clientId))
        {
            return playing.Count > 0;
        }

        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

        return await ctx.Clients
            .AsNoTracking()
            .TagWith("Whether a laser game is on at a kiosk's location, which puts off opening its page again")
            .TagWithCallSite()
            .AnyAsync(x => x.Id == clientId && x.LocationId != null && ctx.Clients.Any(p => playing.Contains(p.Id) && p.LocationId == x.LocationId), cancellationToken);
    }

    // Whatever is happening on the kiosk that a few seconds without this screen would spoil.
    private bool ShouldWait(KioskScreenKey key, DateTime sinceUtc, bool gameOn)
    {
        if (gameOn
            || _signIns.OnKiosk(key.ClientId).Any(x => x.Screen == key)
            || _shows.GetRunningStates().Any(x => x.ClientId == key.ClientId && x.IsTemporaryTrigger)
            || (_usedUtc.TryGetValue(key, out DateTime used) && Now - used < _times.NotUsedFor && Now - sinceUtc < _times.UsePutsOffFor))
        {
            // Another video may be on by the time this is over, and that one is left to end too.
            _videoWaits.TryRemove(key, out _);
            return true;
        }

        if (_shows.GetRunningState(key.ClientId, key.DisplayIndex) is not ProjectionRunState run || !HasVideo(run.CurrentScene))
        {
            return false;
        }

        VideoWait wait = _videoWaits.GetOrAdd(key, new VideoWait(run.RunId, run.StepSequence, Now));

        return wait.RunId == run.RunId && wait.Sequence == run.StepSequence && Now - wait.SinceUtc < _times.VideoPutsOffFor;
    }

    private static bool HasVideo(ShowScene? scene) =>
        scene is not null && (scene.BackgroundKind == SceneBackgroundKind.Video || scene.Layers.Any(x => x.IsActive && x.Kind == SceneLayerKind.Video));

    // The video a screen was waiting for has ended, and the next scene has only just begun.
    private void OnSceneStarted(Guid clientId, int displayIndex, int stepIndex)
    {
        if (!_videoWaits.ContainsKey(new KioskScreenKey(clientId, displayIndex)))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await CheckAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't check kiosk pages as a scene started");
            }
        });
    }

    private void StopLookingAt(KioskScreenKey key)
    {
        _missing.Remove(key);
        _usedUtc.TryRemove(key, out _);
        _videoWaits.TryRemove(key, out _);
    }

    private void Say(KioskScreenKey key, bool working)
    {
        if (_saidWorking.TryGetValue(key, out bool said) && said == working)
        {
            return;
        }

        _saidWorking[key] = working;

        if (working)
        {
            _logger.LogInformation("Kiosk {ClientId} screen {DisplayIndex} has a page with a working token", key.ClientId, key.DisplayIndex);
        }
        else
        {
            _logger.LogWarning("Kiosk {ClientId} screen {DisplayIndex} has a page open with no working token", key.ClientId, key.DisplayIndex);
        }
    }
}
