using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Clients;
using Lanyard.Application.SignalR;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace Lanyard.Application.Services.Projection.Shows;

/// <summary>A cue that didn't do what it should the last time its scene came on.</summary>
/// <param name="Text">In words for people, with the time in it.</param>
public sealed record SceneCueProblem(Guid CueId, SceneCueKind Kind, string Text, DateTime AtUtc);

public interface ISceneCueService
{
    /// <summary>clientId, displayIndex: that screen's problems changed.</summary>
    event Action<Guid, int>? OnProblemsChanged;

    /// <summary>What's wrong with the cues of the show playing on a screen. A cue leaves the list once it works.</summary>
    IReadOnlyList<SceneCueProblem> GetProblems(Guid clientId, int displayIndex);

    /// <summary>
    /// Runs a cue once, now. Lights go back after a few seconds; a clip plays through, and music
    /// stays as the cue sets it. System level: check who is asking first (<see cref="IShowCueService"/>).
    /// </summary>
    Task<Result<bool>> TestAsync(SceneCue cue, Guid kiosk, int companyId);
}

/// <summary>
/// Sets off the lights, clips and music of a show's scenes as they come on screen.
/// </summary>
/// <remarks>
/// The runner says which scene came on; everything after that happens away from its loop, in order
/// for each kiosk and kind, so a slow or missing kiosk never holds up what's on screen.
/// </remarks>
public sealed class SceneCueService(
    IProjectionProgramRunnerService runner,
    IActionRunner actions,
    ISceneCueLights lights,
    IMusicPlayerService music,
    IAudioClipPlaybackService clips,
    IShowPublishEvents publishEvents,
    IKioskEventLog kioskEvents,
    ISystemDbContextFactory contextFactory,
    ILogger<SceneCueService> logger) : ISceneCueService, IHostedService
{
    public const string Source = "Scene cue";
    public const int TestLightsSeconds = 5;

    private readonly SceneCueLeads _leads = new();
    private readonly Dictionary<Guid, Run> _runs = [];
    private readonly Dictionary<(Guid Kiosk, SceneCueKind Kind), Task> _queues = [];
    private readonly ConcurrentDictionary<Guid, (Guid Playlist, DateTime AtUtc)> _musicStarted = [];
    private readonly Lock _lock = new();

    /// <summary>How long a cue waits for a kiosk that isn't connected, in case it's only just coming back. Settable for tests.</summary>
    public TimeSpan ConnectWait { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>How long after music is started, or a kiosk reconnects, its own word on what's playing can take. Settable for tests.</summary>
    public TimeSpan MusicReportWait { get; init; } = TimeSpan.FromSeconds(5);

    public Func<string?, bool> IsConnected { get; init; } = connection => !string.IsNullOrEmpty(connection) && SignalRControlHub.ConnectedIds.Contains(connection);

    public event Action<Guid, int>? OnProblemsChanged;

    /// <summary>One playing of a show on one screen.</summary>
    private sealed class Run
    {
        // Cancelled when its scene changes: a cue still waiting for a kiosk gives up.
        public CancellationTokenSource Scene = new();
        public readonly HashSet<Guid> LightsKiosks = [];
        public ImmutableList<SceneCueProblem> Problems = [];

        // What's on screen, and the lights each kiosk should have until the next lights cue, whether
        // or not this is the screen whose cues count.
        public ShowSceneShown? Last;
        public readonly Dictionary<Guid, List<SceneCue>> Standing = [];
        public bool Paused;
        public required Guid ClientId { get; init; }
        public required int Display { get; init; }
        public required long Order { get; init; }
    }

    /// <summary>What a cue needs to know about where it happens and what it runs.</summary>
    private sealed record Facts(string KioskName, int? LocationId, bool Connected, string? ItemName, bool ItemExists, bool ItemEmpty);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        runner.OnSceneShown += HandleSceneShown;
        runner.OnRunEnded += HandleRunEnded;
        runner.OnProgramPauseChanged += HandlePauseChanged;
        publishEvents.ShowPublished += HandlePublished;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        runner.OnSceneShown -= HandleSceneShown;
        runner.OnRunEnded -= HandleRunEnded;
        runner.OnProgramPauseChanged -= HandlePauseChanged;
        publishEvents.ShowPublished -= HandlePublished;
        return Task.CompletedTask;
    }

    public IReadOnlyList<SceneCueProblem> GetProblems(Guid clientId, int displayIndex)
    {
        lock (_lock)
        {
            // While one show takes over from another, both are here for a moment.
            return _runs.Values.Where(r => r.ClientId == clientId && r.Display == displayIndex).MaxBy(r => r.Order)?.Problems ?? [];
        }
    }

    /// <summary>Everything set off so far is done. For tests.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] busy;

            lock (_lock)
            {
                busy = [.. _queues.Values.Where(t => !t.IsCompleted)];
            }

            if (busy.Length == 0)
            {
                return;
            }

            await Task.WhenAll(busy);
        }
    }

    private void HandleSceneShown(ShowSceneShown shown)
    {
        if (!shown.WithCues || (shown.Scene is ShowScene same && !SceneCueRules.Starts(shown.Start, shown.Previous, same)))
        {
            return;
        }

        List<SceneCue> cues = shown.Scene is ShowScene scene
            ? [.. SceneCues.Parse(scene.CuesJson).Where(c => SceneCueRules.Fires(c, shown.Start))]
            : [];
        CancellationToken sceneOver;
        Dictionary<Guid, List<SceneCue>> lightsByKiosk = LightsByKiosk(cues, shown);
        Dictionary<Guid, List<SceneCue>> stillOn = shown.Scene is null ? [] : LightsByKiosk(SceneCueRules.LightsStillOn(shown.Scenes, shown.SceneIndex, shown.Before), shown);
        List<Guid> lit = [.. lightsByKiosk.Keys.Union(stillOn.Keys)];
        bool moved;
        bool problemsGone;

        lock (_lock)
        {
            IEnumerable<(Guid ShowId, Guid TargetKiosk)> led = [];

            if (!_runs.TryGetValue(shown.RunId, out Run? run))
            {
                run = _runs[shown.RunId] = new Run { ClientId = shown.ClientId, Display = shown.DisplayIndex, Order = shown.RunOrder };
                led = _leads.Start(shown.RunId, shown.RunOrder, shown.ClientId, shown.DisplayIndex);
            }

            // The schedule or a publish put something else on the same run: what the last one set goes with it.
            moved = run.Last is ShowSceneShown last && !IsSameShowing(last, shown);
            problemsGone = moved && run.Problems.Count > 0;

            if (moved)
            {
                run.Problems = [];
                run.Standing.Clear();
                led = run.Last!.ShowId == shown.ShowId ? [] : _leads.Yield(shown.RunId);
            }

            run.Last = shown;

            foreach ((Guid kiosk, List<SceneCue> set) in stillOn.Concat(lightsByKiosk))
            {
                if (set.FindAll(c => c.LightsRun == SceneCueLightsRun.UntilNextCue) is { Count: > 0 } standing)
                {
                    run.Standing[kiosk] = standing;
                }
            }

            run.Scene.Cancel();
            run.Scene = new CancellationTokenSource();
            sceneOver = run.Scene.Token;

            // A kiosk whose lights an earlier scene changed hears that the scene is over.
            HandOver(led.Where(x => x.ShowId != shown.ShowId));

            foreach (Guid kiosk in run.LightsKiosks.Except(lit))
            {
                Enqueue(kiosk, SceneCueKind.Lights, () => moved ? lights.RunEndedAsync(kiosk, shown.RunId) : lights.SceneEndedAsync(kiosk, shown.RunId));
            }

            if (moved)
            {
                run.LightsKiosks.Clear();
            }

            run.LightsKiosks.UnionWith(lit);
        }

        foreach (Guid kiosk in lit)
        {
            Enqueue(kiosk, SceneCueKind.Lights, () => FireLightsAsync(shown, kiosk, lightsByKiosk.GetValueOrDefault(kiosk, []), stillOn.GetValueOrDefault(kiosk, []), moved, sceneOver));
        }

        foreach (SceneCue cue in cues.Where(c => c.Kind != SceneCueKind.Lights))
        {
            Guid kiosk = cue.KioskId ?? shown.ClientId;
            Enqueue(kiosk, cue.Kind, () => FireSoundAsync(shown, kiosk, cue, sceneOver));
        }

        if (problemsGone)
        {
            RaiseProblemsChanged(shown.ClientId, shown.DisplayIndex);
        }
    }

    private static Dictionary<Guid, List<SceneCue>> LightsByKiosk(IEnumerable<SceneCue> cues, ShowSceneShown shown) => cues
        .Where(c => c.Kind == SceneCueKind.Lights)
        .GroupBy(c => c.KioskId ?? shown.ClientId)
        .ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>The same revision of the same show.</summary>
    private static bool IsSameShowing(ShowSceneShown one, ShowSceneShown other) =>
        one.ShowId == other.ShowId && ReferenceEquals(one.Scenes, other.Scenes);

    /// <summary>
    /// The screen whose cues counted has gone, but the show is still on another: that one's lights
    /// carry on, without waiting for it to reach a cue. Caller holds the lock.
    /// </summary>
    private void HandOver(IEnumerable<(Guid ShowId, Guid TargetKiosk)> led)
    {
        foreach ((Guid showId, Guid kiosk) in led)
        {
            foreach (Run next in _runs.Values.Where(r => r.Last?.ShowId == showId && IsOnScreen(r)).OrderBy(r => r.Paused).ThenBy(r => r.Order))
            {
                ShowSceneShown shown = next.Last!;
                List<SceneCue> cues = LightsByKiosk(SceneCues.Parse(shown.Scene?.CuesJson), shown).GetValueOrDefault(kiosk, [])
                    .FindAll(c => c.LightsRun != SceneCueLightsRun.ForSeconds);
                List<SceneCue> under = cues.Any(c => c.LightsRun == SceneCueLightsRun.UntilNextCue) ? [] : next.Standing.GetValueOrDefault(kiosk, []);

                if (cues.Count + under.Count > 0)
                {
                    CancellationToken sceneOver = next.Scene.Token;
                    Enqueue(kiosk, SceneCueKind.Lights, () => FireLightsAsync(shown, kiosk, cues, under, false, sceneOver));
                    break;
                }
            }
        }
    }

    // A replaced run's loop can finish after the new one starts.
    private bool IsOnScreen(Run run) => !_runs.Values.Any(r => r.ClientId == run.ClientId && r.Display == run.Display && r.Order > run.Order);

    private void HandleRunEnded(Guid runId)
    {
        Run? run;

        lock (_lock)
        {
            IReadOnlyList<(Guid, Guid)> led = _leads.End(runId);

            if (!_runs.Remove(runId, out run))
            {
                return;
            }

            run.Scene.Cancel();
            HandOver(led);

            foreach (Guid kiosk in run.LightsKiosks)
            {
                Enqueue(kiosk, SceneCueKind.Lights, () => lights.RunEndedAsync(kiosk, runId));
            }
        }

        if (run.Problems.Count > 0)
        {
            RaiseProblemsChanged(run.ClientId, run.Display);
        }
    }

    // A paused screen isn't reaching its cues, so another showing the same show takes them over.
    private void HandlePauseChanged(Guid clientId, int display, bool isPaused)
    {
        lock (_lock)
        {
            foreach ((Guid runId, Run run) in _runs.Where(r => r.Value.ClientId == clientId && r.Value.Display == display))
            {
                run.Paused = isPaused;

                if (isPaused)
                {
                    _leads.Yield(runId);
                }
            }
        }
    }

    // One thing at a time for each kiosk and kind, in the order they were set off.
    private Task Enqueue(Guid kiosk, SceneCueKind kind, Func<Task> work)
    {
        lock (_lock)
        {
            Task before = _queues.GetValueOrDefault((kiosk, kind), Task.CompletedTask);
            Task next = Task.Run(async () =>
            {
                await before;

                try
                {
                    await work();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "A {Kind} cue on client {ClientId} failed", kind, kiosk);
                }
            });

            _queues[(kiosk, kind)] = next;
            return next;
        }
    }

    /// <param name="stillOn">Lights an earlier scene set, which this one's may only be covering for now.</param>
    /// <param name="moved">The run was on another show or revision before, whose lights this one's don't go back to.</param>
    private async Task FireLightsAsync(ShowSceneShown shown, Guid kiosk, List<SceneCue> cues, List<SceneCue> stillOn, bool moved, CancellationToken sceneOver)
    {
        List<SceneCue> ready = await ReadyAsync(cues);

        if (ready.Count == 0)
        {
            (ready, stillOn) = (await ReadyAsync(stillOn), []);
        }

        if (moved && ready.All(c => c.LightsRun != SceneCueLightsRun.UntilNextCue))
        {
            await lights.RunEndedAsync(kiosk, shown.RunId);
        }

        if (ready.Count == 0)
        {
            // Even so, the scene before is over.
            await lights.SceneEndedAsync(kiosk, shown.RunId);
            return;
        }

        IReadOnlyDictionary<Guid, string> problems = await lights.FireAsync(kiosk, shown.RunId, shown.CompanyId, ready, stillOn);

        foreach (SceneCue cue in ready)
        {
            await NoteAsync(shown, kiosk, cue, problems.GetValueOrDefault(cue.Id));
        }

        async Task<List<SceneCue>> ReadyAsync(List<SceneCue> wanted)
        {
            List<SceneCue> able = [];

            foreach (SceneCue cue in wanted)
            {
                if (await PrepareAsync(shown, kiosk, cue, sceneOver) is not null)
                {
                    able.Add(cue);
                }
            }

            return able;
        }
    }

    private async Task FireSoundAsync(ShowSceneShown shown, Guid kiosk, SceneCue cue, CancellationToken sceneOver)
    {
        if (await PrepareAsync(shown, kiosk, cue, sceneOver) is null)
        {
            return;
        }

        Result<bool> result = cue.Kind == SceneCueKind.Music
            ? await PlayMusicAsync(kiosk, cue, shown.CompanyId)
            : await PlayClipAsync(kiosk, cue, shown.CompanyId, shown.ClientId);

        await NoteAsync(shown, kiosk, cue, result.IsSuccess ? null : result.Error ?? "It couldn't be played.");
    }

    // Null when the cue isn't for this screen to fire, or can't run; the second is noted as a problem.
    private async Task<Facts?> PrepareAsync(ShowSceneShown shown, Guid kiosk, SceneCue cue, CancellationToken sceneOver)
    {
        Facts? facts = await FactsAsync(kiosk, cue, shown.CompanyId);

        if (facts is not null && !SceneCueRules.CanReach(shown.ClientId, shown.LocationId, kiosk, facts.LocationId))
        {
            if (await IsMissedHereAsync(shown, cue))
            {
                Note(shown, facts, cue, $"{facts.KioskName} is at another location");
            }

            return null;
        }

        lock (_lock)
        {
            // One left over from before the screen moved to another show doesn't take the lead back.
            if (!_runs.TryGetValue(shown.RunId, out Run? run) || run.Last?.ShowId != shown.ShowId || !_leads.TryLead(shown.ShowId, kiosk, shown.RunId))
            {
                return null;
            }
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        while (facts is { Connected: false } && !sceneOver.IsCancellationRequested && System.Diagnostics.Stopwatch.GetElapsedTime(started) < ConnectWait)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), sceneOver);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            facts = await FactsAsync(kiosk, cue, shown.CompanyId);
        }

        if (Unready(facts, cue) is not string problem)
        {
            return facts;
        }

        Note(shown, facts, cue, problem);
        return null;
    }

    // One show can be on at several locations, with a cue for each. A cue for another location is only
    // a problem when the scene has none of its kind for this one.
    private async Task<bool> IsMissedHereAsync(ShowSceneShown shown, SceneCue cue)
    {
        List<SceneCue> sameKind = [.. SceneCues.Parse(shown.Scene?.CuesJson).Where(c => c.Kind == cue.Kind)];

        if (sameKind.All(c => c.Id != cue.Id))
        {
            return false;
        }

        List<Guid> kiosks = [.. sameKind.Select(c => c.KioskId ?? shown.ClientId).Distinct()];

        await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

        var locations = await ctx.Clients
            .AsNoTracking()
            .TagWith("Locations of the kiosks a scene's cues happen on, to tell whether any is at the screen's own")
            .TagWithCallSite()
            .Where(c => kiosks.Contains(c.Id) && c.CompanyId == shown.CompanyId)
            .Select(c => new { c.Id, c.LocationId })
            .ToListAsync();

        return !locations.Any(c => SceneCueRules.CanReach(shown.ClientId, shown.LocationId, c.Id, c.LocationId));
    }

    private static string? Unready(Facts? facts, SceneCue cue) =>
        facts is null ? "the kiosk isn't in Lanyard any more"
        : !facts.ItemExists ? cue.Kind switch
        {
            SceneCueKind.Lights => "the DMX scene was deleted",
            SceneCueKind.Clip => "the audio clip was deleted",
            _ => "the playlist was deleted",
        }
        : !facts.Connected ? $"{facts.KioskName} is offline"
        : facts.ItemEmpty ? "the DMX scene has no steps"
        : null;

    private async Task<Facts?> FactsAsync(Guid kiosk, SceneCue cue, int companyId)
    {
        await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

        var client = await ctx.Clients
            .AsNoTracking()
            .TagWith("Name, location and connection of the kiosk a scene cue happens on")
            .TagWithCallSite()
            .Where(c => c.Id == kiosk && c.CompanyId == companyId)
            .Select(c => new { c.Name, c.LocationId, c.MostRecentConnectionId })
            .FirstOrDefaultAsync();

        if (client is null)
        {
            return null;
        }

        var item = cue switch
        {
            { Kind: SceneCueKind.Music, PausesMusic: true } => new { Name = "", Exists = true, Empty = false },
            { Kind: SceneCueKind.Lights } => await ctx.DmxScenes.AsNoTracking()
                .TagWith("Name of the DMX scene a cue runs, and whether it's still there").TagWithCallSite()
                .Where(x => x.Id == cue.ItemId && x.CompanyId == companyId)
                .Select(x => new { x.Name, Exists = x.IsActive, Empty = !x.Steps.Any() })
                .FirstOrDefaultAsync(),
            { Kind: SceneCueKind.Clip } => await ctx.AudioClips.AsNoTracking()
                .TagWith("Name of the audio clip a cue plays, and whether it's still there").TagWithCallSite()
                .Where(x => x.Id == cue.ItemId && x.CompanyId == companyId)
                .Select(x => new { x.Name, Exists = x.DeleteDate == null, Empty = false })
                .FirstOrDefaultAsync(),
            _ => await ctx.Playlists.AsNoTracking()
                .TagWith("Name of the playlist a cue plays, and whether it's still there").TagWithCallSite()
                .Where(x => x.Id == cue.ItemId && x.CompanyId == companyId)
                .Select(x => new { x.Name, Exists = x.DeleteDate == null, Empty = false })
                .FirstOrDefaultAsync(),
        };

        return new Facts(client.Name, client.LocationId, IsConnected(client.MostRecentConnectionId), item?.Name, item?.Exists == true, item?.Empty == true);
    }

    private Task<Result<bool>> PlayClipAsync(Guid kiosk, SceneCue cue, int companyId, Guid? screenKiosk) => actions.RunAsync(new ActionRequest(
        AutomationActionTypes.PlayAudioClip,
        JsonSerializer.Serialize(new { TargetClientId = kiosk, AudioClipId = cue.ItemId }),
        companyId,
        Source,
        screenKiosk,
        AudioClipPlaySource.Show));

    private async Task<Result<bool>> PlayMusicAsync(Guid kiosk, SceneCue cue, int companyId)
    {
        if (cue.PausesMusic)
        {
            return music.GetCurrentPlaybackState(kiosk) == PlaybackState.Playing
                ? await RunMusicAsync(new { TargetClientId = kiosk, Operation = "Pause" })
                : Result<bool>.Ok(true);
        }

        Guid playlist = cue.ItemId!.Value;

        // A show going round reaches this again and again: the music it started carries on.
        if (await IsPlayingAsync(kiosk, playlist))
        {
            return Result<bool>.Ok(true);
        }

        // Paused on this playlist, it carries on from where it was. Anything else starts it.
        Result<bool> played = await RunMusicAsync(new { TargetClientId = kiosk, Operation = "Play", PlaylistId = playlist, ResumeIfLoaded = true });

        if (played.IsSuccess)
        {
            _musicStarted[kiosk] = (playlist, DateTime.UtcNow);
        }

        return played;

        Task<Result<bool>> RunMusicAsync(object parameters) =>
            actions.RunAsync(new ActionRequest(AutomationActionTypes.MusicControl, JsonSerializer.Serialize(parameters), companyId, Source));
    }

    // What's playing is what the kiosk last said, which lags just after music is started and just
    // after a kiosk reconnects. Starting it again then would send the song back to the beginning.
    private async Task<bool> IsPlayingAsync(Guid kiosk, Guid playlist)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        while (true)
        {
            bool playing = music.GetCurrentPlaybackState(kiosk) == PlaybackState.Playing;

            if (playing && music.IsPlaylistLoaded(kiosk, playlist))
            {
                return true;
            }

            bool onPlaylist = music.GetCurrentPlaylist(kiosk)?.Id == playlist;
            bool onItsWay = onPlaylist && (playing || (_musicStarted.TryGetValue(kiosk, out var last) && last.Playlist == playlist && DateTime.UtcNow - last.AtUtc < MusicReportWait));

            if (!onItsWay || System.Diagnostics.Stopwatch.GetElapsedTime(started) >= MusicReportWait)
            {
                return false;
            }

            await Task.Delay(100);
        }
    }

    public async Task<Result<bool>> TestAsync(SceneCue cue, Guid kiosk, int companyId)
    {
        try
        {
            Facts? facts = await FactsAsync(kiosk, cue, companyId);

            if (Unready(facts, cue) is string problem)
            {
                return Result<bool>.Fail($"{char.ToUpperInvariant(problem[0])}{problem[1..]}.");
            }

            Result<bool> result = Result<bool>.Ok(true);

            await Enqueue(kiosk, cue.Kind, async () => result = cue.Kind switch
            {
                SceneCueKind.Lights => await TestLightsAsync(),
                SceneCueKind.Clip => await PlayClipAsync(kiosk, cue, companyId, null),
                _ => await PlayMusicAsync(kiosk, cue, companyId),
            });

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Testing a {Kind} cue on client {ClientId} failed", cue.Kind, kiosk);
            return Result<bool>.Fail("The cue couldn't be tested.");
        }

        async Task<Result<bool>> TestLightsAsync()
        {
            SceneCue forNow = cue with
            {
                LightsRun = SceneCueLightsRun.ForSeconds,
                Seconds = cue.LightsRun == SceneCueLightsRun.ForSeconds ? Math.Min(cue.Seconds, TestLightsSeconds) : TestLightsSeconds,
            };

            IReadOnlyDictionary<Guid, string> problems = await lights.FireAsync(kiosk, null, companyId, [forNow], []);

            return problems.TryGetValue(cue.Id, out string? error) ? Result<bool>.Fail(error) : Result<bool>.Ok(true);
        }
    }

    private async Task NoteAsync(ShowSceneShown shown, Guid kiosk, SceneCue cue, string? problem)
    {
        // The name is only needed to say what went wrong.
        Facts? facts = problem is null ? null : await FactsAsync(kiosk, cue, shown.CompanyId);
        Note(shown, facts, cue, problem);
    }

    private void Note(ShowSceneShown shown, Facts? facts, SceneCue cue, string? problem)
    {
        lock (_lock)
        {
            // The show has gone from the screen, and its problems with it.
            if (!_runs.TryGetValue(shown.RunId, out Run? run) || run.Last is not ShowSceneShown now || !IsSameShowing(now, shown))
            {
                return;
            }

            bool isNew = run.Problems.All(p => p.CueId != cue.Id);

            if (problem is null && isNew)
            {
                return;
            }

            run.Problems = run.Problems.RemoveAll(p => p.CueId == cue.Id);

            if (problem is not null)
            {
                run.Problems = run.Problems.Add(new SceneCueProblem(cue.Id, cue.Kind, Describe(cue, facts, problem), DateTime.UtcNow));
            }

            // Once for each time it starts going wrong: a looping show would fill the timeline.
            if (problem is not null && isNew)
            {
                kioskEvents.CueFailed(shown.ClientId, shown.DisplayIndex, shown.ShowId);
                logger.LogWarning("Cue {CueId} ({Kind}) of show {ShowId} on client {ClientId} display {DisplayIndex} didn't run: {Error}", cue.Id, cue.Kind, shown.ShowId, shown.ClientId, shown.DisplayIndex, problem);
            }
        }

        RaiseProblemsChanged(shown.ClientId, shown.DisplayIndex);
    }

    private static string Describe(SceneCue cue, Facts? facts, string problem)
    {
        string what = cue.Kind switch
        {
            SceneCueKind.Lights => "Lights cue",
            SceneCueKind.Clip => "Audio clip cue",
            _ => "Music cue",
        };

        string name = string.IsNullOrEmpty(facts?.ItemName) ? string.Empty : $" “{facts.ItemName}”";

        return $"{what}{name} didn't run at {RotaTime.ToVenueLocal(DateTime.UtcNow):HH:mm}: {problem.TrimEnd('.')}";
    }

    private void RaiseProblemsChanged(Guid clientId, int display)
    {
        foreach (Action<Guid, int> handler in OnProblemsChanged?.GetInvocationList().Cast<Action<Guid, int>>() ?? [])
        {
            try
            {
                handler(clientId, display);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A cue problem listener failed");
            }
        }
    }

    // Clips should already be on a kiosk when their scene comes on, not start downloading then.
    private void HandlePublished(Guid showId) => _ = Task.Run(async () =>
    {
        try
        {
            await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

            foreach (Guid kiosk in await SceneCueClips.KiosksForAsync(ctx, showId))
            {
                await clips.PrefetchClipsForKioskAsync(kiosk);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't send show {ShowId}'s audio clips to its kiosks ahead", showId);
        }
    });
}
