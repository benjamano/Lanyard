using System.Collections.Immutable;
using Lanyard.Application.Services.Projection;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>
/// Plays shows (projection programs) on kiosk displays: which scene is on screen, for how long,
/// pause, skip, game and video waits, and live data. The kiosk page only draws what this says.
/// </summary>
/// <remarks>
/// A show plays its Published revision. Publishing a new one swaps it in at the next scene
/// boundary, starting from its first scene, so an edit never yanks a scene off screen half-way.
/// A kiosk page attaches to a run rather than owning it: a page that reloads (a dropped
/// connection, a browser restart) while its run is still playing picks the show up where it is,
/// and a run whose pages have all gone keeps playing for <see cref="OrphanGrace"/> in case one
/// comes back before it stops.
/// </remarks>
public class ProjectionProgramRunnerService : IProjectionProgramRunnerService, IDisposable
{
    private readonly ISystemDbContextFactory _factory;
    private readonly IProjectionBindingResolver _bindingResolver;
    private readonly ILaserGameStatusStore _laserGameStatusStore;
    private readonly IShowConversionService _conversion;
    private readonly IShowPublishEvents _publishEvents;
    private readonly ISceneConditionService? _sceneConditions;
    private readonly ILogger<ProjectionProgramRunnerService> _logger;

    public ProjectionProgramRunnerService(
        ISystemDbContextFactory factory,
        IProjectionBindingResolver bindingResolver,
        ILogger<ProjectionProgramRunnerService> logger,
        ILaserGameStatusStore laserGameStatusStore,
        IShowConversionService conversion,
        IShowPublishEvents publishEvents,
        ISceneConditionService? sceneConditions = null)
    {
        _sceneConditions = sceneConditions;
        _factory = factory;
        _bindingResolver = bindingResolver;
        _logger = logger;
        _laserGameStatusStore = laserGameStatusStore;
        _conversion = conversion;
        _publishEvents = publishEvents;

        _publishEvents.ShowPublished += HandleShowPublished;
    }

    private static readonly IReadOnlyDictionary<string, string> NoBoundValues = new Dictionary<string, string>();

    /// <summary>
    /// How often a held scene with live data re-resolves it, in wall-clock time (a paused screen
    /// keeps its data current too). Settable for tests.
    /// </summary>
    public TimeSpan BindingRefreshInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What one unit of a game wait's Give Up After setting is worth: a minute. Settable so tests
    /// can time out in milliseconds.
    /// </summary>
    public TimeSpan GameWaitTimeoutUnit { get; init; } = TimeSpan.FromMinutes(1);

    /// <inheritdoc cref="VideoEndWait.DefaultLoadTimeout"/>
    public TimeSpan VideoLoadTimeout { get; init; } = VideoEndWait.DefaultLoadTimeout;

    /// <inheritdoc cref="VideoEndWait.DefaultEndGrace"/>
    public TimeSpan VideoEndGrace { get; init; } = VideoEndWait.DefaultEndGrace;

    /// <inheritdoc cref="VideoEndWait.DefaultUnknownLengthTimeout"/>
    public TimeSpan VideoUnknownLengthTimeout { get; init; } = VideoEndWait.DefaultUnknownLengthTimeout;

    /// <summary>
    /// How long a run keeps playing once no kiosk page is attached to it, so a page that reloads
    /// carries on where the show was instead of starting it again. Settable for tests.
    /// </summary>
    public TimeSpan OrphanGrace { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// When no scene in the show can show (every one has conditions that don't hold), how long the
    /// screen waits before checking again. Settable for tests.
    /// </summary>
    public TimeSpan NothingToShowWait { get; init; } = TimeSpan.FromSeconds(15);

    public event Action<Guid, int, Guid>? OnProgramStarted;
    public event Action<Guid, int, int>? OnProgramStepAdvanced;
    public event Action<Guid, int, bool>? OnProgramPauseChanged;
    public event Action<Guid, int, Guid>? OnProgramStopped;
    public event Action<Guid, int, Guid>? OnProgramCompletedNaturally;
    public event Action<Guid, int, int>? OnProgramStepValuesChanged;
    public event Action<ShowSceneShown>? OnSceneShown;
    public event Action<Guid>? OnRunEnded;

    /// <summary>
    /// How long after Lanyard itself starts a screen's show counts as picking up where it was rather
    /// than starting, so a server restart puts the lights back without playing every sound again.
    /// Settable for tests.
    /// </summary>
    public TimeSpan RestartGrace { get; init; } = TimeSpan.FromMinutes(3);

    private readonly System.Diagnostics.Stopwatch _sinceServerStart = System.Diagnostics.Stopwatch.StartNew();
    private long _runsStarted;

    /// <summary>A published revision, loaded and checked, ready to play.</summary>
    private sealed record LoadedShow(
        Guid ShowId,
        string Name,
        int RevisionNumber,
        List<ShowScene> Scenes,
        IReadOnlyDictionary<int, ProjectionGameWaitState> GameWaits,
        IReadOnlySet<int> VideoEndWaits);

    private sealed class RunningProgram
    {
        public required Guid RunId { get; init; }

        // The show playing: changes (under _lock) when the display's channel moves to another show.
        public required Guid ProgramId;

        // The display's channel, for a display's own show (not a triggered one): which show to
        // play at each time of day. Null when the page asked for a show the display isn't set to.
        public ChannelInfo? Channel;
        public bool ChannelStale;

        public ShowTriggerPriority Priority;

        // Playing the show's unpublished draft (Preview on screen): a publish doesn't swap into it.
        public bool IsDraftPreview;
        public required CancellationTokenSource Cts { get; init; }
        public required bool IsTemporaryTrigger { get; init; }
        public required bool RepeatInfinitely { get; init; }
        public required int RepeatCount { get; init; }

        // Who live data is resolved for: the show's company and the kiosk's location.
        public required ProjectionBindingContext BindingContext { get; init; }

        // What's playing. Replaced whole (under _lock) when a newer publish is swapped in at a
        // scene boundary, never changed in place: pages hold on to the scene list they were given.
        public required LoadedShow Show { get; set; }

        // Where the run starts (a channel picking up after a triggered show).
        public int StartIndex;

        // Its first scene was already on before: a triggered show handed the screen back, or the
        // server restarted.
        public bool PicksUp;

        // It carries on a channel a triggered show cut into.
        public bool Resumed;

        // The scenes of this show that have been on, latest first. Under _lock.
        public ImmutableList<int> ShownScenes = [];

        // Set as the run takes its screen, under _lock.
        public long Order;

        public required bool WithCues { get; init; }

        // A newer published revision waiting for the current scene to finish.
        public LoadedShow? PendingShow;

        public int CurrentStepIndex;
        public int StepSequence;

        // The current scene was announced because someone asked for it (Skip, or a jump to a
        // scene), so a page draws it afresh even if it's the scene already on screen.
        public bool Redraw;
        public int CompletedPasses;

        // When the current scene started, on PlayClock.
        public TimeSpan SceneStartedAt;

        // When the background video on screen started: earlier than SceneStartedAt for a held
        // copy of a video scene, which carries the same video on.
        public TimeSpan BackgroundStartedAt;

        // What the kiosk page has reported about the current scene's video. Reset under _lock
        // whenever a scene is announced, so a report always belongs to the scene on screen.
        public TimeSpan? VideoLoadedAt;
        public TimeSpan? VideoDuration;
        public bool VideoEnded;

        // The current scene's live values by token key. Replaced whole under _lock.
        public IReadOnlyDictionary<string, string> BoundValues = NoBoundValues;
        public volatile bool IsPaused;

        // Runs only while unpaused (stopped and started under _lock), so a scene's time is
        // measured in exact played time however a pause lines up with a tick.
        public readonly System.Diagnostics.Stopwatch PlayClock = System.Diagnostics.Stopwatch.StartNew();

        // Set by a skip, taken by the run loop when the current hold breaks out.
        public int? PendingStepIndex;

        // Kiosk pages showing this run. At zero, OrphanCts stops it after the grace period.
        public int Attachments;
        public CancellationTokenSource? OrphanCts;
    }

    /// <summary>A display's channel as the runner keeps it: reloaded every couple of minutes, or when it's changed.</summary>
    private sealed record ChannelInfo(Guid SettingsId, Guid DefaultShowId, IReadOnlyList<ShowChannelSlot> Slots, DateTime LoadedUtc);

    /// <summary>Where a display's channel was when a triggered show cut in, so it can pick up there afterwards.</summary>
    private sealed record SuspendedChannel(Guid SettingsId, Guid ShowId, int RevisionNumber, int SceneIndex, int CompletedPasses, ImmutableList<int> ShownScenes, DateTime AtUtc);

    /// <summary>What a trigger asked for, waiting for the kiosk to open its window and start it.</summary>
    /// <summary>
    /// What a trigger asked for. Kept (not used up) while the triggered show plays, so a page that
    /// reloads starts it again the same way; dropped when it finishes, is stopped, or expires.
    /// </summary>
    private sealed record PendingTrigger(Guid ShowId, ShowTriggerRepeat Repeat, ShowTriggerPriority Priority, DateTime AtUtc, bool PlayDraft = false, bool? WithCues = null)
    {
        public bool Started { get; set; }
    }

    private static readonly TimeSpan ChannelReloadInterval = TimeSpan.FromMinutes(2);
    // How long a trigger waits for the kiosk to open its show, and how long its options are kept once it has.
    private static readonly TimeSpan PendingTriggerLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartedTriggerLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan SuspendedLifetime = TimeSpan.FromHours(2);
    private static readonly TimeZoneInfo Venue = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    /// <summary>The venue's local time, for channel dayparts. Settable for tests.</summary>
    public Func<DateTime> VenueNow { get; init; } = () => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Venue);

    private readonly Dictionary<(Guid ClientId, int DisplayIndex), SuspendedChannel> _suspended = [];
    private readonly Dictionary<(Guid ClientId, int DisplayIndex, Guid ShowId), PendingTrigger> _pendingTriggers = [];

    private readonly Dictionary<(Guid ClientId, int DisplayIndex), RunningProgram> _runningPrograms = [];
    private readonly object _lock = new();

    public async Task<Result<Guid>> StartAsync(Guid clientId, int displayIndex, Guid programId, bool repeatInfinitely, int repeatCount, bool isTemporaryTrigger)
    {
        try
        {
            await using ApplicationDbContext context = await _factory.CreateDbContextAsync();

            ProjectionProgram? program = await context.ProjectionPrograms
                .AsNoTracking()
                .TagWith("Active show to start on a kiosk display")
                .TagWithCallSite()
                .Where(p => p.Id == programId && p.IsActive)
                .FirstOrDefaultAsync();

            if (program == null)
            {
                return Result<Guid>.Fail("Projection program not found.");
            }

            // The kiosk page is anonymous and takes both ids from its URL, and this context has no
            // tenant filter, so nothing else stops one company's show playing (and resolving live
            // data) on another company's kiosk.
            var client = await context.Clients
                .AsNoTracking()
                .TagWith("Company, location and party room flag of the kiosk, to check it can play this show")
                .TagWithCallSite()
                .Where(c => c.Id == clientId)
                .Select(c => new { c.CompanyId, c.LocationId, c.PartyRoom })
                .FirstOrDefaultAsync();

            if (client == null || client.CompanyId != program.CompanyId)
            {
                _logger.LogWarning("Refused to start projection program {ProgramId} (company {ProgramCompanyId}) on client {ClientId} (company {ClientCompanyId}): the companies don't match", programId, program.CompanyId, clientId, client?.CompanyId);
                return Result<Guid>.Fail("Projection program does not belong to this kiosk's company.");
            }

            // The display's own show plays its channel: the show its schedule says for now.
            ChannelInfo? channel = null;

            if (!isTemporaryTrigger)
            {
                channel = await LoadChannelAsync(context, clientId, displayIndex, programId);
            }

            // A page coming back to the show that's still playing here (it reloaded, or lost its
            // connection) joins it rather than starting it again. Only for a display's own show: a
            // triggered show that's triggered again is meant to start again from the top.
            lock (_lock)
            {
                if (!isTemporaryTrigger
                    && _runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? existing)
                    && !existing.IsTemporaryTrigger
                    && !existing.Cts.IsCancellationRequested
                    && (channel is not null ? existing.Channel?.SettingsId == channel.SettingsId : existing.ProgramId == programId))
                {
                    existing.Attachments++;
                    CancelOrphanStop(existing);

                    _logger.LogInformation("Kiosk page rejoined projection program {ProgramId} on client {ClientId} display {DisplayIndex} at scene {SceneIndex}", existing.ProgramId, clientId, displayIndex, existing.CurrentStepIndex);

                    return Result<Guid>.Ok(existing.RunId);
                }
            }

            ShowTriggerPriority priority = ShowTriggerPriority.Normal;
            bool playDraft = false;
            bool? withCues = null;
            bool triggered = false;

            // A trigger that chose how its show repeats overrides the screen's own setting.
            if (isTemporaryTrigger && TakePendingTrigger(clientId, displayIndex, programId) is PendingTrigger trigger)
            {
                priority = trigger.Priority;
                playDraft = trigger.PlayDraft;
                withCues = trigger.WithCues;
                triggered = true;

                switch (trigger.Repeat)
                {
                    case ShowTriggerRepeat.Once:
                        repeatInfinitely = false;
                        repeatCount = 0;
                        break;
                    case ShowTriggerRepeat.LoopUntilStopped:
                        repeatInfinitely = true;
                        break;
                }
            }

            Guid playId = channel is null ? programId : ShowChannel.Resolve(channel.DefaultShowId, channel.Slots, VenueNow());
            ProjectionProgram playing = program;

            if (playId != programId)
            {
                ProjectionProgram? scheduled = await context.ProjectionPrograms
                    .AsNoTracking()
                    .TagWith("The show scheduled for this time, if it is another active show of the same company")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(p => p.Id == playId && p.IsActive && p.CompanyId == program.CompanyId);

                // A scheduled show that's gone plays the usual one instead.
                playing = scheduled ?? program;
            }

            Result<LoadedShow> loaded = await LoadPublishedShowAsync(context, playing, playDraft ? ShowRevisionState.Draft : ShowRevisionState.Published);

            // A draft hasn't been through Publish's checks (it may never have been, if it was
            // converted, and a file or dashboard may have gone since it was saved): run them now.
            if (playDraft && loaded.IsSuccess)
            {
                Result<bool> valid = ShowValidator.Validate(loaded.Data!.Scenes);
                string? referenceError = valid.IsSuccess ? await ShowService.CheckReferencesAsync(context, program.CompanyId, loaded.Data.Scenes) : null;

                if (!valid.IsSuccess || referenceError is not null)
                {
                    return Result<Guid>.Fail($"The draft can't play yet: {valid.Error ?? referenceError}");
                }
            }

            // A scheduled show that can't play (never published, say) gives way to the usual one.
            if (!loaded.IsSuccess && playing.Id != program.Id)
            {
                _logger.LogWarning("Client {ClientId} display {DisplayIndex}: scheduled show {ShowId} can't play ({Error}), playing its usual show", clientId, displayIndex, playing.Id, loaded.Error);
                playing = program;
                loaded = await LoadPublishedShowAsync(context, playing);
            }

            if (!loaded.IsSuccess)
            {
                _logger.LogWarning("Refused to start projection program {ProgramId} on client {ClientId}: {Error}", playing.Id, clientId, loaded.Error);
                return Result<Guid>.Fail(loaded.Error!);
            }

            Guid runId = Guid.NewGuid();
            CancellationTokenSource cts = new();

            RunningProgram run = new()
            {
                RunId = runId,
                ProgramId = playing.Id,
                Channel = channel,
                Priority = priority,
                IsDraftPreview = playDraft,
                Cts = cts,
                IsTemporaryTrigger = isTemporaryTrigger,
                RepeatInfinitely = repeatInfinitely,
                RepeatCount = repeatCount,
                BindingContext = new ProjectionBindingContext(program.CompanyId, client.LocationId, clientId, DateTime.UtcNow, client.PartyRoom),
                Show = loaded.Data!,
                Attachments = 1,
                WithCues = withCues ?? !playDraft,
                PicksUp = !triggered && _sinceServerStart.Elapsed < RestartGrace,
            };

            lock (_lock)
            {
                // A channel coming back after a triggered show picks up where it was, if it's still
                // on the same show and revision.
                if (!isTemporaryTrigger
                    && _suspended.Remove((clientId, displayIndex), out SuspendedChannel? suspended)
                    && DateTime.UtcNow - suspended.AtUtc < SuspendedLifetime
                    && suspended.SettingsId == channel?.SettingsId
                    && suspended.ShowId == run.ProgramId
                    && suspended.RevisionNumber == run.Show.RevisionNumber
                    && suspended.SceneIndex < run.Show.Scenes.Count)
                {
                    run.StartIndex = suspended.SceneIndex;
                    run.CompletedPasses = suspended.CompletedPasses;
                    run.ShownScenes = suspended.ShownScenes;
                    run.PicksUp = true;
                    run.Resumed = true;
                }

                // Replace whatever this display was playing, so playback follows the latest start.
                if (_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? existing))
                {
                    // A triggered show cutting into the channel: remember where the channel was.
                    if (isTemporaryTrigger && !existing.IsTemporaryTrigger && existing.Channel is ChannelInfo existingChannel && existing.StepSequence > 0)
                    {
                        _suspended[(clientId, displayIndex)] = new SuspendedChannel(
                            existingChannel.SettingsId, existing.ProgramId, existing.Show.RevisionNumber,
                            Math.Max(existing.CurrentStepIndex, 0), existing.CompletedPasses, existing.ShownScenes, DateTime.UtcNow);
                    }

                    existing.Cts.Cancel();
                }

                run.Order = ++_runsStarted;
                _runningPrograms[(clientId, displayIndex)] = run;
            }

            programId = run.ProgramId;

            Raise(OnProgramStarted, clientId, displayIndex, programId);

            _logger.LogInformation("Started projection program {ProgramId} revision {RevisionNumber} for client {ClientId} display {DisplayIndex} ({SceneCount} scenes, repeatInfinitely: {RepeatInfinitely}, repeatCount: {RepeatCount}, temporary: {IsTemporary})", programId, run.Show.RevisionNumber, clientId, displayIndex, run.Show.Scenes.Count, repeatInfinitely, repeatCount, isTemporaryTrigger);

            _ = Task.Run(() => RunProgramLoopAsync(clientId, displayIndex, run, cts.Token));

            return Result<Guid>.Ok(runId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting projection program {ProgramId} for client {ClientId} display {DisplayIndex}", programId, clientId, displayIndex);
            return Result<Guid>.Fail("An error occurred while starting the projection program.");
        }
    }

    /// <summary>
    /// The show's published revision, converted from its old steps first if it never has been.
    /// Every game wait's laser kiosk is checked against the show's company: this context has no
    /// tenant filter, so without it a show could follow another company's games. Fails closed.
    /// </summary>
    private async Task<Result<LoadedShow>> LoadPublishedShowAsync(ApplicationDbContext context, ProjectionProgram program, ShowRevisionState state = ShowRevisionState.Published)
    {
        ShowRevision? published = await LoadPublishedRevisionAsync(context, program.Id, state);

        if (published is null)
        {
            await _conversion.EnsureConvertedAsync(program.Id);
            published = await LoadPublishedRevisionAsync(context, program.Id, state);
        }

        if (published is null)
        {
            return Result<LoadedShow>.Fail(state == ShowRevisionState.Draft ? "This show has nothing to preview yet." : "This show hasn't been published yet.");
        }

        List<ShowScene> scenes = published.Scenes.OrderBy(s => s.SortOrder).ToList();

        if (scenes.Count == 0)
        {
            return Result<LoadedShow>.Fail("This show has no scenes.");
        }

        Dictionary<int, GameWaitSettings> settingsByIndex = [];

        for (int i = 0; i < scenes.Count; i++)
        {
            if (scenes[i].AdvanceKind != SceneAdvanceKind.GameEvent)
            {
                continue;
            }

            Result<GameWaitSettings> parsed = GameWaitSettings.ParseJson(scenes[i].AdvanceSettingsJson);

            if (!parsed.IsSuccess)
            {
                return Result<LoadedShow>.Fail($"Scene {i + 1}: {parsed.Error}");
            }

            settingsByIndex[i] = parsed.Data!;
        }

        Dictionary<int, ProjectionGameWaitState> waits = [];

        if (settingsByIndex.Count > 0)
        {
            List<Guid> kioskIds = [.. settingsByIndex.Values.Select(s => s.KioskClientId).Distinct()];

            var kiosks = await context.Clients
                .AsNoTracking()
                .TagWith("Names and companies of the laser kiosks that Wait for Game scenes watch")
                .TagWithCallSite()
                .Where(c => kioskIds.Contains(c.Id))
                .Select(c => new { c.Id, c.CompanyId, c.Name })
                .ToDictionaryAsync(c => c.Id);

            foreach ((int index, GameWaitSettings settings) in settingsByIndex)
            {
                if (!kiosks.TryGetValue(settings.KioskClientId, out var kiosk) || kiosk.CompanyId != program.CompanyId)
                {
                    return Result<LoadedShow>.Fail($"Scene {index + 1} waits for a laser kiosk that isn't available. Choose its kiosk again.");
                }

                waits[index] = new ProjectionGameWaitState(settings.Event, settings.KioskClientId, kiosk.Name, settings.SecondsLeft, settings.GiveUpAfterMinutes);
            }
        }

        HashSet<int> videoEndWaits = [.. scenes
            .Select((scene, index) => (scene, index))
            .Where(x => x.scene.AdvanceKind == SceneAdvanceKind.VideoEnds && ShowValidator.FindAdvanceVideo(x.scene) is not null)
            .Select(x => x.index)];

        return Result<LoadedShow>.Ok(new LoadedShow(program.Id, program.Name, published.RevisionNumber, scenes, waits, videoEndWaits));
    }

    private static async Task<ShowRevision?> LoadPublishedRevisionAsync(ApplicationDbContext context, Guid programId, ShowRevisionState state = ShowRevisionState.Published) =>
        await context.ShowRevisions
            .AsNoTracking()
            .TagWith("The show revision in the wanted state (published or draft) with its scenes and layers, to play it")
            .TagWithCallSite()
            .Include(r => r.Scenes.Where(s => s.IsActive))
                .ThenInclude(s => s.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot))
            .Where(r => r.ProjectionProgramId == programId && r.IsActive && r.State == state)
            .AsSplitQuery()
            .FirstOrDefaultAsync();

    private void HandleShowPublished(Guid showId)
    {
        List<RunningProgram> runs;

        lock (_lock)
        {
            runs = [.. _runningPrograms.Values.Where(r => r.ProgramId == showId && !r.IsDraftPreview)];
        }

        if (runs.Count == 0)
        {
            return;
        }

        // Off the publisher's thread: loading the revision is a database read.
        _ = Task.Run(async () =>
        {
            try
            {
                await using ApplicationDbContext context = await _factory.CreateDbContextAsync();

                ProjectionProgram? program = await context.ProjectionPrograms
                    .AsNoTracking()
                    .TagWith("Active show by id, to reload what it plays after a change")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(p => p.Id == showId && p.IsActive);

                if (program is null)
                {
                    return;
                }

                Result<LoadedShow> loaded = await LoadPublishedShowAsync(context, program);

                if (!loaded.IsSuccess)
                {
                    _logger.LogWarning("Screens playing show {ShowId} keep the revision they have: the new one can't play ({Error})", showId, loaded.Error);
                    return;
                }

                lock (_lock)
                {
                    foreach (RunningProgram run in runs.Where(r => !r.Cts.IsCancellationRequested))
                    {
                        run.PendingShow = loaded.Data;
                    }
                }

                _logger.LogInformation("Show {ShowId} revision {RevisionNumber} will replace what {RunCount} screen(s) are playing at their next scene", showId, loaded.Data!.RevisionNumber, runs.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't pick up the new revision of show {ShowId}", showId);
            }
        });
    }

    private async Task RunProgramLoopAsync(Guid clientId, int displayIndex, RunningProgram run, CancellationToken token)
    {
        bool completedNaturally = false;

        try
        {
            int index;
            LoadedShow show;

            lock (_lock)
            {
                index = run.StartIndex;
            }


            lock (_lock)
            {
                show = run.Show;
            }

            if (index > 0)
            {
                _logger.LogInformation("Client {ClientId} display {DisplayIndex} picks show {ProgramId} up at scene {SceneIndex}", clientId, displayIndex, run.ProgramId, index);
            }

            bool switched = false;
            bool asked = false;
            bool picksUp = run.PicksUp;
            bool resumed = run.Resumed;
            int skippedInARow = 0;
            bool showingNothing = false;

            while (!token.IsCancellationRequested)
            {
                ShowScene scene = show.Scenes[index];

                // A scene whose "show only when…" conditions don't hold is skipped, by the same
                // rules as reaching the end of it.
                if (_sceneConditions is not null
                    && !string.IsNullOrWhiteSpace(scene.ConditionsJson)
                    && !await _sceneConditions.IsShownAsync(scene.ConditionsJson, run.BindingContext.CompanyId, token))
                {
                    // Nothing in the show can show: clear the screen (once), wait a moment, and look
                    // again, still picking up a publish, the schedule or a skip meanwhile.
                    if (++skippedInARow >= show.Scenes.Count)
                    {
                        skippedInARow = 0;

                        if (!showingNothing)
                        {
                            showingNothing = true;
                            picksUp = false;
                            ShowNothing(clientId, displayIndex, run);
                            RaiseSceneShown(clientId, displayIndex, run, show, -1, null, SceneStart.Reached, []);
                        }

                        await Task.Delay(NothingToShowWait, token);

                        if (await ScheduledSwapAsync(clientId, displayIndex, run, token) is LoadedShow scheduledNow)
                        {
                            TakePendingStepIndex(run);
                            TakePendingShow(run);
                            show = scheduledNow;
                            index = 0;
                            continue;
                        }

                        if (TakePendingShow(run) is LoadedShow published && published.ShowId == show.ShowId)
                        {
                            TakePendingStepIndex(run);
                            show = published;
                            index = 0;
                            continue;
                        }

                        if (TakePendingStepIndex(run) is int askedIndex && askedIndex < show.Scenes.Count)
                        {
                            index = askedIndex;
                            asked = true;
                            continue;
                        }
                    }

                    ProjectionStepPosition skip = ProjectionSequence.Advance(index, show.Scenes.Count, run.CompletedPasses, run.RepeatInfinitely, run.RepeatCount);

                    if (skip.Finished)
                    {
                        completedNaturally = true;
                        break;
                    }

                    // The scene that was on can't show any more, so the next one hasn't been on yet.
                    if (resumed)
                    {
                        picksUp = false;
                    }

                    index = skip.Index;

                    lock (_lock)
                    {
                        run.CompletedPasses = skip.CompletedPasses;
                    }

                    continue;
                }

                showingNothing = false;
                skippedInARow = 0;

                // Resolved before the scene is announced, so its first paint already shows live
                // data rather than flashing the fallback.
                IReadOnlyDictionary<string, string> boundValues = await ResolveBoundValuesAsync(run, scene, token);

                ShowScene? previous;
                IReadOnlyList<int> before;

                lock (_lock)
                {
                    if (!ReferenceEquals(run.Show, show))
                    {
                        run.ShownScenes = [];
                    }

                    before = resumed ? run.ShownScenes : [];
                    run.ShownScenes = run.ShownScenes.Remove(index).Insert(0, index);

                    // The revision and the index into it change together, so nobody reading the
                    // state ever sees one revision's scenes with the other's index.
                    previous = run.StepSequence > 0 && ReferenceEquals(run.Show, show) && run.CurrentStepIndex >= 0 && run.CurrentStepIndex < show.Scenes.Count
                        ? show.Scenes[run.CurrentStepIndex]
                        : null;

                    // The show, its id and the index into it change together, so nobody reading the
                    // state sees one show's id with another's scenes.
                    if (run.ProgramId != show.ShowId)
                    {
                        run.ProgramId = show.ShowId;
                        run.CompletedPasses = 0;
                        switched = true;
                    }

                    run.Show = show;
                    run.CurrentStepIndex = index;
                    run.StepSequence++;
                    run.Redraw = asked;
                    run.BoundValues = boundValues;
                    run.SceneStartedAt = run.PlayClock.Elapsed;

                    // A held copy of a video scene carries on the same video, and so does the same
                    // scene coming round again by itself, so its playing time carries on too (for a
                    // page that joins part-way).
                    if (!ContinuesBackground(previous, scene) && (asked || !RepeatsScene(previous, scene)))
                    {
                        run.BackgroundStartedAt = run.SceneStartedAt;
                    }

                    run.VideoLoadedAt = null;
                    run.VideoDuration = null;
                    run.VideoEnded = false;
                }

                if (switched)
                {
                    switched = false;
                    Raise(OnProgramStarted, clientId, displayIndex, show.ShowId);
                }

                SceneStart start = asked ? SceneStart.Asked : picksUp ? SceneStart.PickedUp : SceneStart.Reached;
                asked = false;
                picksUp = false;
                resumed = false;
                Raise(OnProgramStepAdvanced, clientId, displayIndex, index);
                RaiseSceneShown(clientId, displayIndex, run, show, index, previous, start, before);

                await HoldSceneAsync(clientId, displayIndex, index, run, show, scene, token);

                ProjectionStepPosition next = ProjectionSequence.Advance(index, show.Scenes.Count, run.CompletedPasses, run.RepeatInfinitely, run.RepeatCount);

                // The channel's schedule moved on to another show: it starts from its first scene.
                if (await ScheduledSwapAsync(clientId, displayIndex, run, token) is LoadedShow scheduled)
                {
                    TakePendingStepIndex(run);
                    TakePendingShow(run);
                    show = scheduled;
                    index = 0;
                    continue;
                }

                // A newer publish takes over from its first scene, whatever a skip asked for. A show
                // that was finishing anyway still finishes: it doesn't play the new one again.
                if (TakePendingShow(run) is LoadedShow newer && newer.ShowId == show.ShowId)
                {
                    TakePendingStepIndex(run);

                    if (next.Finished)
                    {
                        completedNaturally = true;
                        break;
                    }

                    _logger.LogInformation("Client {ClientId} display {DisplayIndex} moves to show {ProgramId} revision {RevisionNumber}", clientId, displayIndex, run.ProgramId, newer.RevisionNumber);

                    show = newer;
                    index = 0;
                    continue;
                }

                int? pending = TakePendingStepIndex(run);

                if (pending.HasValue)
                {
                    index = pending.Value;
                    asked = true;
                    continue;
                }

                if (next.Finished)
                {
                    completedNaturally = true;
                    break;
                }

                index = next.Index;

                lock (_lock)
                {
                    run.CompletedPasses = next.CompletedPasses;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, replaced by a newer run on this display, or no page came back in time.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Projection program {ProgramId} playback failed for client {ClientId} display {DisplayIndex}", run.ProgramId, clientId, displayIndex);
        }
        finally
        {
            lock (_lock)
            {
                if (_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running) && running.RunId == run.RunId)
                {
                    _runningPrograms.Remove((clientId, displayIndex));
                }

                CancelOrphanStop(run);
            }

            run.Cts.Dispose();

            _logger.LogInformation("Stopped projection program {ProgramId} for client {ClientId} display {DisplayIndex} (completed naturally: {CompletedNaturally})", run.ProgramId, clientId, displayIndex, completedNaturally);

            Raise(OnProgramStopped, clientId, displayIndex, run.ProgramId);
            RaiseEach(OnRunEnded, run.RunId);

            if (completedNaturally && run.IsTemporaryTrigger)
            {
                lock (_lock)
                {
                    ForgetTrigger(clientId, displayIndex, run.ProgramId);
                }

                Raise(OnProgramCompletedNaturally, clientId, displayIndex, run.ProgramId);
            }
        }
    }

    /// <summary>As the three-part <c>Raise</c>, for events that carry one thing.</summary>
    private void RaiseEach<T>(Action<T>? handlers, T value)
    {
        foreach (Action<T> handler in handlers?.GetInvocationList().Cast<Action<T>>() ?? [])
        {
            try
            {
                handler(value);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A show listener failed");
            }
        }
    }

    private void RaiseSceneShown(Guid clientId, int displayIndex, RunningProgram run, LoadedShow show, int index, ShowScene? previous, SceneStart start, IReadOnlyList<int> before)
    {
        if (OnSceneShown is null)
        {
            return;
        }

        RaiseEach(OnSceneShown, new ShowSceneShown(
            run.RunId, run.Order, clientId, displayIndex, show.ShowId, show.Name, run.BindingContext.CompanyId, run.BindingContext.LocationId,
            show.Scenes, index, previous, start, before, run.WithCues));
    }

    /// <summary>
    /// Raises an event to each subscriber on its own, so a page whose handler throws can neither
    /// end the run (these are raised from its loop) nor stop the other pages hearing.
    /// </summary>
    private void Raise<T1, T2, T3>(Action<T1, T2, T3>? handlers, T1 a, T2 b, T3 c)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (Action<T1, T2, T3> handler in handlers.GetInvocationList().Cast<Action<T1, T2, T3>>())
        {
            try
            {
                handler(a, b, c);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A projection program listener failed");
            }
        }
    }

    /// <summary>
    /// Takes the scene off screen when nothing in the show can show: the state has no current scene
    /// (index -1), and pages draw nothing until a scene is announced again.
    /// </summary>
    private void ShowNothing(Guid clientId, int displayIndex, RunningProgram run)
    {
        lock (_lock)
        {
            run.CurrentStepIndex = -1;
            run.StepSequence++;
            run.BoundValues = NoBoundValues;
            run.SceneStartedAt = run.PlayClock.Elapsed;
        }

        _logger.LogInformation("Client {ClientId} display {DisplayIndex}: no scene in show {ProgramId} can show right now", clientId, displayIndex, run.ProgramId);

        Raise(OnProgramStepAdvanced, clientId, displayIndex, -1);
    }

    private static IReadOnlyList<string> TokenKeys(ShowScene scene)
    {
        List<string> keys = [];

        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive))
        {
            switch (layer.Kind)
            {
                case SceneLayerKind.Text:
                    keys.AddRange(ShowTokens.Find(SceneLayerSettingsJson.Deserialize<TextLayerSettings>(layer.SettingsJson).Text).Select(t => t.Key));
                    break;
                case SceneLayerKind.Title:
                    TitleLayerSettings title = SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(layer.SettingsJson);
                    keys.AddRange(ShowTokens.Find(title.Title).Select(t => t.Key));
                    keys.AddRange(ShowTokens.Find(title.Subtitle).Select(t => t.Key));
                    break;
                case SceneLayerKind.Clock:
                    keys.AddRange(ShowTokens.Find(SceneLayerSettingsJson.Deserialize<ClockLayerSettings>(layer.SettingsJson).Label).Select(t => t.Key));
                    break;
                case SceneLayerKind.Countdown:
                    keys.AddRange(ShowTokens.Find(SceneLayerSettingsJson.Deserialize<CountdownLayerSettings>(layer.SettingsJson).Label).Select(t => t.Key));
                    break;
                case SceneLayerKind.QrCode:
                    keys.AddRange(ShowTokens.Find(SceneLayerSettingsJson.Deserialize<QrCodeLayerSettings>(layer.SettingsJson).Caption).Select(t => t.Key));
                    break;
            }
        }

        return [.. keys.Distinct(StringComparer.Ordinal)];
    }

    private async Task<IReadOnlyDictionary<string, string>> ResolveBoundValuesAsync(RunningProgram run, ShowScene scene, CancellationToken token)
    {
        IReadOnlyList<string> keys = TokenKeys(scene);

        if (keys.Count == 0)
        {
            return NoBoundValues;
        }

        ProjectionBindingContext context = run.BindingContext with { NowUtc = DateTime.UtcNow };

        // The resolver never throws and has its own per-source timeout and cache.
        string?[] values = await Task.WhenAll(keys.Select(key => _bindingResolver.ResolveTextAsync(key, context, token)));

        Dictionary<string, string> resolved = new(StringComparer.Ordinal);

        for (int i = 0; i < keys.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(values[i]))
            {
                resolved[keys[i]] = values[i]!;
            }
        }

        return resolved;
    }

    /// <summary>
    /// Re-resolves a held scene's live data, and tells the kiosk only if something changed, so an
    /// unchanged leaderboard doesn't re-render every refresh.
    /// </summary>
    private async Task RefreshBoundValuesAsync(Guid clientId, int displayIndex, int stepIndex, int stepSequence, RunningProgram run, ShowScene scene, CancellationToken token)
    {
        IReadOnlyDictionary<string, string> refreshed = await ResolveBoundValuesAsync(run, scene, token);

        lock (_lock)
        {
            if (run.StepSequence != stepSequence || HaveSameValues(run.BoundValues, refreshed))
            {
                return;
            }

            run.BoundValues = refreshed;
        }

        Raise(OnProgramStepValuesChanged, clientId, displayIndex, stepIndex);
    }

    private static bool HaveSameValues(IReadOnlyDictionary<string, string> current, IReadOnlyDictionary<string, string> refreshed)
    {
        return current.Count == refreshed.Count
            && refreshed.All(kvp => current.TryGetValue(kvp.Key, out string? value) && value == kvp.Value);
    }

    /// <summary>
    /// Holds a scene until its advance rule says to move on, or a skip or stop arrives, keeping
    /// its live data fresh meanwhile.
    /// </summary>
    private async Task HoldSceneAsync(Guid clientId, int displayIndex, int stepIndex, RunningProgram run, LoadedShow show, ShowScene scene, CancellationToken token)
    {
        int stepSequence;

        lock (_lock)
        {
            stepSequence = run.StepSequence;
        }

        bool hasTokens = TokenKeys(scene).Count > 0;
        System.Diagnostics.Stopwatch sinceResolved = System.Diagnostics.Stopwatch.StartNew();

        // Wall-clock, not played time: the data on a paused screen should stay current too. The
        // hold is measured on PlayClock, so time spent resolving never stretches the scene.
        async Task RefreshIfDueAsync()
        {
            if (hasTokens && sinceResolved.Elapsed >= BindingRefreshInterval)
            {
                sinceResolved.Restart();
                await RefreshBoundValuesAsync(clientId, displayIndex, stepIndex, stepSequence, run, scene, token);
            }
        }

        if (show.GameWaits.TryGetValue(stepIndex, out ProjectionGameWaitState? gameWait))
        {
            await HoldUntilGameEventAsync(clientId, displayIndex, stepIndex, run, gameWait, RefreshIfDueAsync, token);
            return;
        }

        if (show.VideoEndWaits.Contains(stepIndex))
        {
            await HoldUntilVideoEndsAsync(clientId, displayIndex, stepIndex, run, RefreshIfDueAsync, token);
            return;
        }

        TimeSpan? hold = scene.AdvanceKind == SceneAdvanceKind.Manual
            ? null
            : ProjectionSequence.EffectiveHold(scene.DurationMilliseconds);

        // Paused time never counts toward the hold (PlayClock stops), so resuming carries the
        // scene on where it left off.
        TimeSpan startedAt = GetPlayedTime(run);

        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (HasPendingStepIndex(run))
            {
                return;
            }

            TimeSpan played = GetPlayedTime(run) - startedAt;

            if (hold.HasValue && played >= hold.Value)
            {
                return;
            }

            await RefreshIfDueAsync();

            int delay = hold.HasValue
                ? ComputeHoldDelayMilliseconds(hold.Value, played, run.IsPaused)
                : ProjectionSequence.TickMilliseconds;

            await Task.Delay(delay, token);
        }
    }

    /// <summary>
    /// Holds a scene until its laser kiosk reports the game event, the wait's timeout runs out, or
    /// a skip or stop arrives. The status store's event sees every publish in order, so a short
    /// Get ready can't slip between two ticks; the loop also reads the store each tick for the
    /// starting status and in case a publish lands while subscribing. The automation engine's
    /// transition channel is never read here: it has exactly one reader.
    /// </summary>
    private async Task HoldUntilGameEventAsync(Guid clientId, int displayIndex, int stepIndex, RunningProgram run, ProjectionGameWaitState gameWait, Func<Task> refreshIfDue, CancellationToken token)
    {
        GameEventWait wait = new(gameWait.Event, gameWait.KioskClientId, gameWait.SecondsLeft);
        TimeSpan? timeout = gameWait.GiveUpAfterMinutes is > 0 ? GameWaitTimeoutUnit * gameWait.GiveUpAfterMinutes.Value : null;

        // Runs on the SignalR hub's thread for every kiosk's publish, so it only filters and
        // records; it must never throw back into the hub.
        void OnStatusUpdated(LaserGameStatusDTO status)
        {
            try
            {
                wait.Observe(status);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking a game status publish for the projection program on client {ClientId} display {DisplayIndex}", clientId, displayIndex);
            }
        }

        _laserGameStatusStore.OnStatusUpdated += OnStatusUpdated;

        // A wait that's met straight away would otherwise return without awaiting anything, and a
        // repeating show made only of such scenes would spin the run loop flat out.
        bool hasYielded = false;

        try
        {
            TimeSpan startedAt = GetPlayedTime(run);

            while (true)
            {
                token.ThrowIfCancellationRequested();

                if (HasPendingStepIndex(run))
                {
                    return;
                }

                _laserGameStatusStore.TryGetStatus(gameWait.KioskClientId, out LaserGameStatusDTO? current);
                wait.Observe(current);

                // A paused scene stays on screen: an event that arrives meanwhile is remembered and
                // moves on as soon as playback resumes.
                if (wait.Satisfied && !run.IsPaused)
                {
                    if (!hasYielded)
                    {
                        await Task.Delay(ProjectionSequence.TickMilliseconds, token);
                    }

                    _logger.LogInformation("Projection program {ProgramId} on client {ClientId} display {DisplayIndex}: scene {SceneIndex} saw {GameEvent} on kiosk {KioskClientId}", run.ProgramId, clientId, displayIndex, stepIndex, gameWait.Event, gameWait.KioskClientId);
                    return;
                }

                TimeSpan played = GetPlayedTime(run) - startedAt;

                if (timeout.HasValue && played >= timeout.Value)
                {
                    _logger.LogInformation("Projection program {ProgramId} on client {ClientId} display {DisplayIndex}: scene {SceneIndex} gave up waiting for {GameEvent} on kiosk {KioskClientId} after {TimeoutMinutes} minutes", run.ProgramId, clientId, displayIndex, stepIndex, gameWait.Event, gameWait.KioskClientId, gameWait.GiveUpAfterMinutes);
                    return;
                }

                await refreshIfDue();

                int delay = timeout.HasValue
                    ? ComputeHoldDelayMilliseconds(timeout.Value, played, run.IsPaused)
                    : ProjectionSequence.TickMilliseconds;

                await Task.Delay(delay, token);
                hasYielded = true;
            }
        }
        finally
        {
            _laserGameStatusStore.OnStatusUpdated -= OnStatusUpdated;
        }
    }

    /// <summary>
    /// Holds a "when the video ends" scene until the kiosk page reports its video finished, or a
    /// skip or stop arrives. Gives up after <see cref="VideoLoadTimeout"/> if the page never
    /// reports the video loading (no page showing it, or the file won't load); once it has, after
    /// the video's length plus <see cref="VideoEndGrace"/>, counted from when it loaded, or after
    /// <see cref="VideoUnknownLengthTimeout"/> if the browser can't tell its length. All of these
    /// are measured in played time, and the kiosk pauses the video when the show pauses, so a
    /// pause never runs one out.
    /// </summary>
    private async Task HoldUntilVideoEndsAsync(Guid clientId, int displayIndex, int stepIndex, RunningProgram run, Func<Task> refreshIfDue, CancellationToken token)
    {
        TimeSpan startedAt = GetPlayedTime(run);

        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (HasPendingStepIndex(run))
            {
                return;
            }

            bool ended;
            TimeSpan? loadedAt;
            TimeSpan? duration;

            lock (_lock)
            {
                ended = run.VideoEnded;
                loadedAt = run.VideoLoadedAt;
                duration = run.VideoDuration;
            }

            // An end reported while paused is remembered and moves on once playback resumes.
            if (ended && !run.IsPaused)
            {
                _logger.LogInformation("Projection program {ProgramId} on client {ClientId} display {DisplayIndex}: scene {SceneIndex}'s video finished", run.ProgramId, clientId, displayIndex, stepIndex);
                return;
            }

            // Measured from the scene's start: the deadline itself is moved on by a slow load.
            TimeSpan limit = loadedAt is null
                ? VideoLoadTimeout
                : loadedAt.Value - startedAt + (duration is null ? VideoUnknownLengthTimeout : duration.Value + VideoEndGrace);

            TimeSpan played = GetPlayedTime(run) - startedAt;

            if (played >= limit)
            {
                if (loadedAt is null)
                {
                    _logger.LogWarning("Projection program {ProgramId} on client {ClientId} display {DisplayIndex}: scene {SceneIndex}'s video didn't load within {TimeoutSeconds}s, moving on", run.ProgramId, clientId, displayIndex, stepIndex, VideoLoadTimeout.TotalSeconds);
                }
                else
                {
                    _logger.LogWarning("Projection program {ProgramId} on client {ClientId} display {DisplayIndex}: scene {SceneIndex}'s video (length {DurationSeconds}s) didn't report finishing, moving on", run.ProgramId, clientId, displayIndex, stepIndex, duration?.TotalSeconds);
                }

                return;
            }

            await refreshIfDue();

            await Task.Delay(ComputeHoldDelayMilliseconds(limit, played, run.IsPaused), token);
        }
    }

    public Result<bool> ReportVideoLoaded(Guid clientId, int displayIndex, Guid runId, int stepSequence, double durationSeconds)
    {
        lock (_lock)
        {
            Result<RunningProgram> found = FindVideoWaitRun(clientId, displayIndex, runId, stepSequence);

            if (!found.IsSuccess)
            {
                return Result<bool>.Fail(found.Error!);
            }

            RunningProgram run = found.Data!;

            // The first report starts the clock. A later one (the browser working out the length
            // after all) only fills the length in.
            run.VideoLoadedAt ??= run.PlayClock.Elapsed;

            // Some files (recorded WebMs, streams) don't know their length: NaN, Infinity or -1.
            if (double.IsFinite(durationSeconds) && durationSeconds >= 0)
            {
                run.VideoDuration = TimeSpan.FromSeconds(durationSeconds);
            }

            return Result<bool>.Ok(true);
        }
    }

    public Result<bool> ReportVideoEnded(Guid clientId, int displayIndex, Guid runId, int stepSequence)
    {
        lock (_lock)
        {
            Result<RunningProgram> found = FindVideoWaitRun(clientId, displayIndex, runId, stepSequence);

            if (!found.IsSuccess)
            {
                return Result<bool>.Fail(found.Error!);
            }

            found.Data!.VideoEnded = true;
            return Result<bool>.Ok(true);
        }
    }

    // Caller holds _lock. Only the run on the display, still on the scene announcement the page
    // drew, and waiting for its video takes a report: a late one from a replaced page, an earlier
    // scene, or the previous pass of the same scene is dropped.
    private Result<RunningProgram> FindVideoWaitRun(Guid clientId, int displayIndex, Guid runId, int stepSequence)
    {
        if (!_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? run) || run.RunId != runId)
        {
            return Result<RunningProgram>.Fail("That run isn't playing on this display any more.");
        }

        if (run.StepSequence != stepSequence)
        {
            return Result<RunningProgram>.Fail("The run has moved on from that scene.");
        }

        if (!run.Show.VideoEndWaits.Contains(run.CurrentStepIndex))
        {
            return Result<RunningProgram>.Fail("The current scene doesn't wait for its video to end.");
        }

        return Result<RunningProgram>.Ok(run);
    }

    /// <inheritdoc cref="ProjectionSequence.ComputeHoldDelayMilliseconds"/>
    public static int ComputeHoldDelayMilliseconds(TimeSpan hold, TimeSpan played, bool isPaused)
    {
        return ProjectionSequence.ComputeHoldDelayMilliseconds(hold, played, isPaused);
    }

    private TimeSpan GetPlayedTime(RunningProgram run)
    {
        lock (_lock)
        {
            return run.PlayClock.Elapsed;
        }
    }

    private bool HasPendingStepIndex(RunningProgram run)
    {
        lock (_lock)
        {
            return run.PendingStepIndex.HasValue;
        }
    }

    private int? TakePendingStepIndex(RunningProgram run)
    {
        lock (_lock)
        {
            int? pending = run.PendingStepIndex;
            run.PendingStepIndex = null;

            return pending;
        }
    }

    private LoadedShow? TakePendingShow(RunningProgram run)
    {
        lock (_lock)
        {
            LoadedShow? pending = run.PendingShow;
            run.PendingShow = null;

            return pending;
        }
    }

    /// <summary>
    /// The display's channel, if <paramref name="programId"/> is the show the display is set to play
    /// (its URL can name another, an old link for example, which then just plays as it is).
    /// </summary>
    private static async Task<ChannelInfo?> LoadChannelAsync(ApplicationDbContext context, Guid clientId, int displayIndex, Guid programId)
    {
        var settings = await context.ClientProjectionSettings
            .AsNoTracking()
            .TagWith("The display's assigned show and its schedule slots, for the show channel")
            .TagWithCallSite()
            .Where(s => s.ClientId == clientId && s.DisplayIndex == displayIndex && s.IsActive && s.ProjectionProgramId == programId)
            .Select(s => new
            {
                s.Id,
                s.ProjectionProgramId,
                Slots = s.ScheduleSlots
                    .Where(x => x.IsActive && x.ProjectionProgram != null && x.ProjectionProgram.IsActive)
                    .OrderBy(x => x.SortOrder)
                    .Select(x => new { x.ProjectionProgramId, x.Days, x.StartTime, x.EndTime })
                    .ToList(),
            })
            .FirstOrDefaultAsync();

        return settings is null
            ? null
            : new ChannelInfo(
                settings.Id,
                settings.ProjectionProgramId,
                [.. settings.Slots.Select(x => new ShowChannelSlot(x.ProjectionProgramId, (ShowDays)x.Days, x.StartTime, x.EndTime))],
                DateTime.UtcNow);
    }

    /// <summary>
    /// At a scene boundary: if the run's channel now wants another show, loads it and makes it the
    /// run's show. Null when the channel stays on what it's playing (or the run has no channel).
    /// </summary>
    private async Task<LoadedShow?> ScheduledSwapAsync(Guid clientId, int displayIndex, RunningProgram run, CancellationToken token)
    {
        ChannelInfo? channel;
        bool reload;
        Guid current;

        lock (_lock)
        {
            channel = run.Channel;
            reload = run.ChannelStale || (channel is not null && DateTime.UtcNow - channel.LoadedUtc > ChannelReloadInterval);
            current = run.ProgramId;
        }

        if (channel is null)
        {
            return null;
        }

        try
        {
            await using ApplicationDbContext context = await _factory.CreateDbContextAsync(token);

            if (reload)
            {
                ChannelInfo? fresh = await LoadChannelAsync(context, clientId, displayIndex, channel.DefaultShowId);

                lock (_lock)
                {
                    // The display was set to another show: its page reloads with that one, so this
                    // run keeps its schedule until then.
                    channel = fresh ?? channel with { LoadedUtc = DateTime.UtcNow };
                    run.Channel = channel;
                    run.ChannelStale = false;
                }
            }

            Guid wanted = ShowChannel.Resolve(channel.DefaultShowId, channel.Slots, VenueNow());

            if (wanted == current)
            {
                return null;
            }

            ProjectionProgram? program = await context.ProjectionPrograms
                .AsNoTracking()
                .TagWith("The scheduled show to swap to, if it is active and in the same company")
                .TagWithCallSite()
                .FirstOrDefaultAsync(p => p.Id == wanted && p.IsActive && p.CompanyId == run.BindingContext.CompanyId, token);

            if (program is null)
            {
                return null;
            }

            Result<LoadedShow> loaded = await LoadPublishedShowAsync(context, program);

            if (!loaded.IsSuccess)
            {
                _logger.LogWarning("Client {ClientId} display {DisplayIndex}: its schedule says show {ShowId}, which can't play ({Error})", clientId, displayIndex, wanted, loaded.Error);
                return null;
            }

            _logger.LogInformation("Client {ClientId} display {DisplayIndex}: its schedule moves from show {FromShowId} to {ToShowId}", clientId, displayIndex, current, wanted);

            // The run takes the new id when the show's first scene is announced, with its scenes.
            return loaded.Data;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Couldn't check the schedule for client {ClientId} display {DisplayIndex}", clientId, displayIndex);
            return null;
        }
    }

    public void ChannelChanged(Guid clientId, int displayIndex)
    {
        lock (_lock)
        {
            if (_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? run))
            {
                run.ChannelStale = true;
            }
        }
    }

    public void ExpectTrigger(Guid clientId, int displayIndex, Guid showId, ShowTriggerRepeat repeat, ShowTriggerPriority priority, bool playDraft = false, bool? withCues = null)
    {
        lock (_lock)
        {
            _pendingTriggers[(clientId, displayIndex, showId)] = new PendingTrigger(showId, repeat, priority, DateTime.UtcNow, playDraft, withCues);
        }
    }

    public Result<bool> CanTrigger(Guid clientId, int displayIndex, ShowTriggerPriority priority)
    {
        lock (_lock)
        {
            if (_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? run)
                && run.IsTemporaryTrigger
                && run.Priority > priority)
            {
                return Result<bool>.Fail($"\"{run.Show.Name}\" is playing there and can't be cut into.");
            }

            // A higher-priority trigger still on its way (the kiosk hasn't opened it yet) counts too.
            if (_pendingTriggers.Any(p => p.Key.ClientId == clientId && p.Key.DisplayIndex == displayIndex
                    && !p.Value.Started && p.Value.Priority > priority
                    && DateTime.UtcNow - p.Value.AtUtc < PendingTriggerLifetime))
            {
                return Result<bool>.Fail("A higher-priority show is about to play there and can't be cut into.");
            }

            return Result<bool>.Ok(true);
        }
    }

    // Caller doesn't hold _lock.
    private PendingTrigger? TakePendingTrigger(Guid clientId, int displayIndex, Guid showId)
    {
        lock (_lock)
        {
            if (!_pendingTriggers.TryGetValue((clientId, displayIndex, showId), out PendingTrigger? pending))
            {
                return null;
            }

            TimeSpan age = DateTime.UtcNow - pending.AtUtc;

            if (age > (pending.Started ? StartedTriggerLifetime : PendingTriggerLifetime))
            {
                _pendingTriggers.Remove((clientId, displayIndex, showId));
                return null;
            }

            pending.Started = true;
            return pending;
        }
    }

    // Caller holds _lock. The trigger is done with: its options don't apply to a later start.
    private void ForgetTrigger(Guid clientId, int displayIndex, Guid showId) =>
        _pendingTriggers.Remove((clientId, displayIndex, showId));

    public Result<bool> Pause(Guid clientId, int displayIndex) => SetPaused(clientId, displayIndex, true);

    public Result<bool> Resume(Guid clientId, int displayIndex) => SetPaused(clientId, displayIndex, false);

    private Result<bool> SetPaused(Guid clientId, int displayIndex, bool isPaused)
    {
        try
        {
            lock (_lock)
            {
                if (!_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running))
                {
                    return Result<bool>.Fail("No projection program is running on that display.");
                }

                if (running.IsPaused == isPaused)
                {
                    return Result<bool>.Ok(true);
                }

                running.IsPaused = isPaused;

                if (isPaused)
                {
                    running.PlayClock.Stop();
                }
                else
                {
                    running.PlayClock.Start();
                }
            }

            _logger.LogInformation("Projection program on client {ClientId} display {DisplayIndex} was {PauseState}", clientId, displayIndex, isPaused ? "paused" : "resumed");

            Raise(OnProgramPauseChanged, clientId, displayIndex, isPaused);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing pause state for client {ClientId} display {DisplayIndex}", clientId, displayIndex);
            return Result<bool>.Fail("An error occurred while changing the projection program's pause state.");
        }
    }

    public Result<bool> SkipToStep(Guid clientId, int displayIndex, int stepIndex)
    {
        try
        {
            lock (_lock)
            {
                if (!_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running))
                {
                    return Result<bool>.Fail("No projection program is running on that display.");
                }

                if (stepIndex < 0 || stepIndex >= running.Show.Scenes.Count)
                {
                    return Result<bool>.Fail("That scene isn't in the running show.");
                }

                // The run loop notices this within one tick, abandons the current hold and
                // jumps - deliberately not a cancellation, which would end the whole run.
                running.PendingStepIndex = stepIndex;
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error skipping to scene {SceneIndex} for client {ClientId} display {DisplayIndex}", stepIndex, clientId, displayIndex);
            return Result<bool>.Fail("An error occurred while skipping to the requested scene.");
        }
    }

    public Result<bool> SkipToNextStep(Guid clientId, int displayIndex) => SkipRelative(clientId, displayIndex, 1);

    public Result<bool> SkipToPreviousStep(Guid clientId, int displayIndex) => SkipRelative(clientId, displayIndex, -1);

    private Result<bool> SkipRelative(Guid clientId, int displayIndex, int offset)
    {
        int target;

        lock (_lock)
        {
            if (!_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running))
            {
                return Result<bool>.Fail("No projection program is running on that display.");
            }

            // Wraps in both directions so next/previous never dead-ends at either end.
            int count = running.Show.Scenes.Count;
            target = ((running.CurrentStepIndex + offset) % count + count) % count;
        }

        return SkipToStep(clientId, displayIndex, target);
    }

    public Result<bool> Stop(Guid clientId, int displayIndex, Guid? runId = null)
    {
        try
        {
            lock (_lock)
            {
                if (_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running)
                    && (runId == null || running.RunId == runId.Value))
                {
                    if (running.IsTemporaryTrigger)
                    {
                        ForgetTrigger(clientId, displayIndex, running.ProgramId);
                    }

                    running.Cts.Cancel();
                }
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping projection program for client {ClientId} display {DisplayIndex}", clientId, displayIndex);
            return Result<bool>.Fail("An error occurred while stopping the projection program.");
        }
    }

    public void Release(Guid clientId, int displayIndex, Guid runId)
    {
        CancellationTokenSource orphan;
        RunningProgram run;

        lock (_lock)
        {
            if (!_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running) || running.RunId != runId)
            {
                return;
            }

            running.Attachments = Math.Max(0, running.Attachments - 1);

            if (running.Attachments > 0)
            {
                return;
            }

            // A triggered show is never rejoined, so there's nothing to wait for.
            if (running.IsTemporaryTrigger)
            {
                running.Cts.Cancel();
                return;
            }

            CancelOrphanStop(running);
            running.OrphanCts = orphan = new CancellationTokenSource();
            run = running;
        }

        _ = StopOrphanAfterGraceAsync(clientId, displayIndex, run, orphan.Token);
    }

    // Caller holds _lock.
    private static void CancelOrphanStop(RunningProgram run)
    {
        if (run.OrphanCts is CancellationTokenSource orphan)
        {
            run.OrphanCts = null;
            orphan.Cancel();
            orphan.Dispose();
        }
    }

    private async Task StopOrphanAfterGraceAsync(Guid clientId, int displayIndex, RunningProgram run, CancellationToken orphanToken)
    {
        try
        {
            await Task.Delay(OrphanGrace, orphanToken);
        }
        catch (OperationCanceledException)
        {
            // A page came back, or the run ended anyway.
            return;
        }

        lock (_lock)
        {
            // Only while it's still this display's run: once its loop has ended, its token is disposed.
            if (run.Attachments > 0
                || !_runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? current)
                || current.RunId != run.RunId
                || run.Cts.IsCancellationRequested)
            {
                return;
            }

            CancelOrphanStop(run);
            run.Cts.Cancel();
        }

        _logger.LogInformation("Stopped projection program {ProgramId} on client {ClientId} display {DisplayIndex}: no kiosk page came back within {GraceSeconds}s", run.ProgramId, clientId, displayIndex, OrphanGrace.TotalSeconds);
    }

    /// <summary>
    /// Whether <paramref name="scene"/> carries on <paramref name="previous"/>'s background video
    /// rather than starting its own. The kiosk page makes the same call (KioskDisplay).
    /// </summary>
    public static bool ContinuesBackground(ShowScene? previous, ShowScene scene) =>
        previous is not null
        && scene.ContinuePreviousBackground
        && scene.BackgroundKind == SceneBackgroundKind.Video
        && previous.BackgroundKind == SceneBackgroundKind.Video
        && previous.BackgroundFileId == scene.BackgroundFileId;

    /// <summary>
    /// Whether <paramref name="scene"/> is <paramref name="previous"/> (from the same show) coming
    /// round again: a one-scene show on repeat. Pages leave it on screen as it is rather than
    /// drawing it afresh, unless someone skipped to it (<see cref="ProjectionRunState.Redraw"/>).
    /// A scene that moves on when its video ends is drawn afresh, so the video plays again.
    /// </summary>
    public static bool RepeatsScene(ShowScene? previous, ShowScene scene) =>
        previous is not null
        && previous.Id == scene.Id
        && scene.AdvanceKind != SceneAdvanceKind.VideoEnds;

    public ProjectionRunState? GetRunningState(Guid clientId, int displayIndex)
    {
        lock (_lock)
        {
            return _runningPrograms.TryGetValue((clientId, displayIndex), out RunningProgram? running)
                ? ToState(clientId, displayIndex, running)
                : null;
        }
    }

    public List<ProjectionRunState> GetRunningStates()
    {
        lock (_lock)
        {
            return [.. _runningPrograms.Select(kvp => ToState(kvp.Key.ClientId, kvp.Key.DisplayIndex, kvp.Value))];
        }
    }

    // Caller holds _lock.
    private static ProjectionRunState ToState(Guid clientId, int displayIndex, RunningProgram running)
    {
        LoadedShow show = running.Show;
        ProjectionStepPosition next = ProjectionSequence.Advance(running.CurrentStepIndex, show.Scenes.Count, running.CompletedPasses, running.RepeatInfinitely, running.RepeatCount);

        return new ProjectionRunState
        {
            RunId = running.RunId,
            ClientId = clientId,
            DisplayIndex = displayIndex,
            ProgramId = running.ProgramId,
            ProgramName = show.Name,
            Scenes = show.Scenes,
            RevisionNumber = show.RevisionNumber,
            CurrentStepIndex = running.CurrentStepIndex,
            NextStepIndex = next.Finished ? null : next.Index,
            StepSequence = running.StepSequence,
            Redraw = running.Redraw,
            ScenePlayed = running.StepSequence == 0 ? TimeSpan.Zero : running.PlayClock.Elapsed - running.SceneStartedAt,
            BackgroundPlayed = running.StepSequence == 0 ? TimeSpan.Zero : running.PlayClock.Elapsed - running.BackgroundStartedAt,
            IsPaused = running.IsPaused,
            IsTemporaryTrigger = running.IsTemporaryTrigger,
            BoundValues = running.BoundValues,
            GameWait = show.GameWaits.GetValueOrDefault(running.CurrentStepIndex)
        };
    }

    public void Dispose()
    {
        _publishEvents.ShowPublished -= HandleShowPublished;
        GC.SuppressFinalize(this);
    }
}
