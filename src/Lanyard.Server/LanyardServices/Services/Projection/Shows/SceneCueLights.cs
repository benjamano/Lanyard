using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Projection.Shows;

public interface ISceneCueLights
{
    /// <summary>
    /// Runs a scene's lights cues on one kiosk, in place of whatever was running there. The first
    /// time, how the lights were is remembered, for when the show ends.
    /// </summary>
    /// <param name="runId">The run whose show has the lights now. Null for a test, which leaves them with whoever had them.</param>
    /// <param name="under">Lights to go back to once cues that are only for now are over, when the show set them before it was interrupted. Not started yet.</param>
    /// <returns>What went wrong, by cue id.</returns>
    Task<IReadOnlyDictionary<Guid, string>> FireAsync(Guid kiosk, Guid? runId, int companyId, IReadOnlyList<SceneCue> cues, IReadOnlyList<SceneCue> under);

    /// <summary>The run's scene is over and the next doesn't change this kiosk's lights: lights that were only for it go.</summary>
    Task SceneEndedAsync(Guid kiosk, Guid runId);

    /// <summary>Puts the lights back how they were, unless another show has them or somebody has changed them.</summary>
    Task RunEndedAsync(Guid kiosk, Guid runId);
}

/// <summary>
/// The lights shows have changed, kiosk by kiosk: what each was like before, what the show has set,
/// and whether anyone else has touched them since.
/// </summary>
/// <remarks>
/// Kept in memory only. After a server restart in the middle of a show, "before" is the show's own look.
/// </remarks>
public sealed class SceneCueLights(
    IActionRunner actions,
    IDmxService dmx,
    IDmxSceneRunnerService scenes,
    ISystemDbContextFactory contextFactory,
    ILogger<SceneCueLights> logger) : ISceneCueLights
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, Hold> _holds = new();

    /// <summary>One kiosk's lights while a show has them. Changed under the kiosk's gate, except by the watchers.</summary>
    private sealed class Hold
    {
        public required Guid Kiosk { get; init; }
        public required int CompanyId { get; init; }

        public Guid? Owner;

        public required IReadOnlyDictionary<int, byte> LevelsBefore { get; init; }
        public required List<RunningDmxScene> RunningBefore { get; init; }

        // Until the next lights cue, and only for now. The levels under the second kind are kept, as
        // it can use channels the first doesn't.
        public List<SceneCue> Standing = [];
        public List<SceneCue> Temporary = [];
        public IReadOnlyDictionary<int, byte> LevelsUnderTemporary = ImmutableDictionary<int, byte>.Empty;
        public ImmutableHashSet<int> TemporaryChannels = [];

        // What was last started, and what of the show's to start again when a test is over.
        public List<SceneCue> Started = [];
        public List<SceneCue> UnderTest = [];
        public bool Testing;

        // Counts up with each change, so a timer that's been overtaken does nothing.
        public int Version;

        // Read by the watchers, on whatever thread changed the lights, so replaced whole.
        public volatile ImmutableHashSet<Guid> Ours = [];
        public volatile ImmutableHashSet<Guid> OursLooping = [];
        public volatile ImmutableHashSet<int> Channels = [];
        public volatile bool Busy;
        public volatile bool ChangedByOthers;

        public Action? StopWatching;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> FireAsync(Guid kiosk, Guid? runId, int companyId, IReadOnlyList<SceneCue> cues, IReadOnlyList<SceneCue> under)
    {
        using IDisposable held = await EnterAsync(kiosk);

        Hold? hold = _holds.GetValueOrDefault(kiosk);

        if (hold is { ChangedByOthers: true })
        {
            // Somebody else set the lights since: that's what they go back to now.
            await StopAsync(kiosk, hold.Ours);
            Forget(hold);
            hold = null;
        }

        hold ??= await TakeAsync(kiosk, companyId);
        hold.Owner = runId ?? hold.Owner;

        List<SceneCue> standing = [.. cues.Where(c => c.LightsRun == SceneCueLightsRun.UntilNextCue)];
        List<SceneCue> temporary = [.. cues.Except(standing)];

        // The show came round to the lights that are already on: a chase carries on rather than jumping back.
        if (temporary.Count == 0 && hold.Temporary.Count == 0 && IsAlreadyOn(hold, standing))
        {
            hold.Standing = standing;
            return ImmutableDictionary<Guid, string>.Empty;
        }

        hold.Busy = true;

        try
        {
            hold.Version++;

            if (runId is not null)
            {
                hold.UnderTest = [];
            }
            else if (!hold.Testing)
            {
                hold.UnderTest = hold.Temporary.Any(c => c.LightsRun == SceneCueLightsRun.UntilSceneEnds)
                    ? [.. hold.Started.Where(c => c.LightsRun != SceneCueLightsRun.ForSeconds)]
                    : [];
            }

            hold.Testing = runId is null;

            (bool setsStanding, bool setsTemporary) = (standing.Count > 0, temporary.Count > 0);
            List<SceneCue> lastStanding = hold.Standing;
            HashSet<int> coming = await ChannelsAsync(cues.Select(c => c.ItemId!.Value));

            await StopAllAsync(kiosk);

            // Whatever only the last lights used goes back first, or it would stay as they left it.
            if (setsStanding)
            {
                await PutBackAsync(kiosk, hold.LevelsUnderTemporary, hold.TemporaryChannels);
                await PutBackAsync(kiosk, hold.LevelsBefore, [.. (await ChannelsAsync(lastStanding.Select(c => c.ItemId!.Value))).Except(coming)]);
                hold.TemporaryChannels = [];
                hold.Standing = standing;
            }
            else
            {
                await PutBackAsync(kiosk, hold.LevelsUnderTemporary, hold.TemporaryChannels.Except(coming));
                hold.TemporaryChannels = hold.TemporaryChannels.Intersect(coming);
                hold.Standing = under.Count > 0 ? [.. under] : hold.Standing;
            }

            if (setsTemporary && hold.TemporaryChannels.IsEmpty)
            {
                hold.LevelsUnderTemporary = await LevelsAsync(kiosk);
            }

            hold.Temporary = temporary;

            Dictionary<Guid, string> problems = await StartAsync(hold, cues);
            hold.Standing.RemoveAll(c => problems.ContainsKey(c.Id));
            hold.Temporary.RemoveAll(c => problems.ContainsKey(c.Id));

            // None of them could start: what was on before them comes back.
            bool lostStanding = setsStanding && hold.Standing.Count == 0;

            if (lostStanding)
            {
                hold.Standing = [.. lastStanding.Where(c => !problems.ContainsKey(c.Id))];
            }

            if (hold.Temporary.Count == 0 && (setsTemporary || lostStanding))
            {
                await EndTemporaryAsync(hold);
            }

            foreach (int seconds in hold.Temporary.Where(c => c.LightsRun == SceneCueLightsRun.ForSeconds).Select(c => c.Seconds).Distinct())
            {
                _ = EndAfterAsync(hold, hold.Version, seconds);
            }

            return problems;
        }
        finally
        {
            hold.Busy = false;
        }
    }

    public async Task SceneEndedAsync(Guid kiosk, Guid runId)
    {
        using IDisposable held = await EnterAsync(kiosk);

        if (_holds.TryGetValue(kiosk, out Hold? hold) && hold.Owner == runId)
        {
            hold.UnderTest = [];
            await DropTemporaryAsync(hold, c => c.LightsRun == SceneCueLightsRun.UntilSceneEnds);
        }
    }

    public async Task RunEndedAsync(Guid kiosk, Guid runId)
    {
        using IDisposable held = await EnterAsync(kiosk);

        if (!_holds.TryGetValue(kiosk, out Hold? hold) || hold.Owner != runId)
        {
            return;
        }

        hold.Busy = true;

        if (hold.ChangedByOthers)
        {
            // Theirs stays, but nothing of the show's keeps running with no show to stop it.
            await StopAsync(kiosk, hold.Ours);
            Forget(hold);
            logger.LogInformation("Left the lights on client {ClientId} as they are: they were changed during the show", kiosk);
            return;
        }

        await RestoreAsync(hold);
    }

    // Caller holds the gate.
    private async Task<Hold> TakeAsync(Guid kiosk, int companyId)
    {
        List<RunningDmxScene> running = scenes.GetRunningScenes(kiosk);

        Dictionary<int, byte> levels = await LevelsAsync(kiosk);

        Hold hold = new() { Kiosk = kiosk, CompanyId = companyId, LevelsBefore = levels, RunningBefore = running, Busy = true };

        IDisposable subscription = dmx.SubscribeToLevelsUnderneath(kiosk, batch => OnLevelsChanged(hold, batch));
        void Started(Guid client, Guid scene) => OnSceneStarted(hold, client, scene);
        void Stopped(Guid client, Guid scene) => OnSceneStopped(hold, client, scene);
        scenes.OnSceneStarted += Started;
        scenes.OnSceneStopped += Stopped;

        hold.StopWatching = () =>
        {
            subscription.Dispose();
            scenes.OnSceneStarted -= Started;
            scenes.OnSceneStopped -= Stopped;
        };

        _holds[kiosk] = hold;
        return hold;
    }

    private void OnLevelsChanged(Hold hold, IReadOnlyList<DmxChannel> batch)
    {
        // While one of ours runs, only a channel it doesn't use says it was somebody else.
        if (!hold.Busy && (batch.Any(c => !hold.Channels.Contains(c.Address))
            || !scenes.GetRunningSceneIds(hold.Kiosk).Any(hold.Ours.Contains)))
        {
            hold.ChangedByOthers = true;
        }
    }

    private void OnSceneStarted(Hold hold, Guid client, Guid scene)
    {
        if (client == hold.Kiosk && !hold.Ours.Contains(scene) && !Flashes(hold).Contains(scene))
        {
            hold.ChangedByOthers = true;
        }
    }

    // A scene that loops doesn't stop by itself, so somebody stopped it.
    private void OnSceneStopped(Hold hold, Guid client, Guid scene)
    {
        if (client == hold.Kiosk && !hold.Busy && hold.OursLooping.Contains(scene) && !scenes.GetRunningSceneIds(client).Contains(scene))
        {
            hold.ChangedByOthers = true;
        }
    }

    // Momentary scenes somebody has on over the show's. They leave nothing behind, so they don't change the lights.
    private List<Guid> Flashes(Hold hold) =>
        [.. scenes.GetRunningScenes(hold.Kiosk).Where(r => r.IsMomentary && !hold.Ours.Contains(r.SceneId)).Select(r => r.SceneId)];

    private bool IsAlreadyOn(Hold hold, List<SceneCue> standing)
    {
        HashSet<Guid> wanted = [.. standing.Select(c => c.ItemId!.Value)];

        return !hold.ChangedByOthers
            && wanted.SetEquals(hold.Standing.Select(c => c.ItemId!.Value))
            && wanted.SetEquals(scenes.GetRunningSceneIds(hold.Kiosk).Except(Flashes(hold)));
    }

    private async Task<Dictionary<Guid, string>> StartAsync(Hold hold, IReadOnlyList<SceneCue> cues)
    {
        Dictionary<Guid, string> problems = [];
        ImmutableHashSet<Guid> ids = [.. cues.Select(c => c.ItemId!.Value)];
        ImmutableHashSet<int> channels = [.. await ChannelsAsync(ids)];

        hold.Ours = ids;
        hold.Channels = hold.Channels.Union(channels);

        foreach (SceneCue cue in cues)
        {
            Result<bool> started = await actions.RunAsync(ToRequest(cue, hold.Kiosk, hold.CompanyId));

            if (!started.IsSuccess)
            {
                problems[cue.Id] = started.Error ?? "The DMX scene couldn't start.";
            }
        }

        hold.Started = [.. cues.Where(c => !problems.ContainsKey(c.Id))];
        hold.OursLooping = [.. scenes.GetRunningScenes(hold.Kiosk).Where(r => r.Loops && r.EndsAtUtc is null).Select(r => r.SceneId)];

        List<SceneCue> temporary = [.. cues.Where(c => c.LightsRun != SceneCueLightsRun.UntilNextCue)];

        if (temporary.Count > 0)
        {
            hold.TemporaryChannels = hold.TemporaryChannels.Union(await ChannelsAsync(temporary.Select(c => c.ItemId!.Value)));
        }

        return problems;
    }

    private static ActionRequest ToRequest(SceneCue cue, Guid kiosk, int companyId) => new(
        AutomationActionTypes.DmxSceneControl,
        JsonSerializer.Serialize(new
        {
            TargetClientId = kiosk,
            Operation = DmxSceneControlActionExecutor.StartScene,
            SceneId = cue.ItemId,
            HoldMilliseconds = cue.LightsRun == SceneCueLightsRun.ForSeconds ? cue.Seconds * 1000 : (int?)null,
        }),
        companyId,
        SceneCueService.Source);

    private async Task EndAfterAsync(Hold hold, int version, int seconds)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            using IDisposable held = await EnterAsync(hold.Kiosk);

            if (hold.Version == version && _holds.GetValueOrDefault(hold.Kiosk) == hold)
            {
                await DropTemporaryAsync(hold, c => c.LightsRun == SceneCueLightsRun.ForSeconds && c.Seconds <= seconds);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Couldn't end a timed lights cue on client {ClientId}", hold.Kiosk);
        }
    }

    // Caller holds the gate.
    private async Task DropTemporaryAsync(Hold hold, Predicate<SceneCue> over)
    {
        List<SceneCue> dropped = hold.Temporary.FindAll(over);

        if (dropped.Count == 0)
        {
            return;
        }

        hold.Busy = true;

        try
        {
            hold.Temporary = [.. hold.Temporary.Except(dropped)];

            if (hold.Temporary.Count > 0)
            {
                // Others are still on: only what this one alone was using goes back.
                HashSet<Guid> going = [.. dropped.Select(c => c.ItemId!.Value).Except(hold.Temporary.Select(c => c.ItemId!.Value))];
                HashSet<int> staying = await ChannelsAsync(hold.Temporary.Select(c => c.ItemId!.Value));

                hold.OursLooping = hold.OursLooping.Except(going);
                await StopAsync(hold.Kiosk, going);
                await PutBackAsync(hold.Kiosk, hold.LevelsUnderTemporary, [.. (await ChannelsAsync(going)).Except(staying)]);
                return;
            }

            await EndTemporaryAsync(hold);
        }
        finally
        {
            hold.Busy = false;
        }
    }

    // Back to the lights the show had set, or if it hadn't set any, to how they were before it.
    private async Task EndTemporaryAsync(Hold hold)
    {
        hold.Version++;

        if (hold.ChangedByOthers)
        {
            await StopAsync(hold.Kiosk, hold.Ours);
            Forget(hold);
            return;
        }

        hold.Testing = false;

        if (hold.UnderTest.Count > 0)
        {
            List<SceneCue> again = hold.UnderTest;
            HashSet<int> coming = await ChannelsAsync(again.Select(c => c.ItemId!.Value));
            hold.UnderTest = [];

            await StopAllAsync(hold.Kiosk);
            await PutBackAsync(hold.Kiosk, hold.LevelsUnderTemporary, hold.TemporaryChannels.Except(coming));
            hold.TemporaryChannels = hold.TemporaryChannels.Intersect(coming);

            await StartAsync(hold, again);
            hold.Temporary = [.. hold.Started.Where(c => c.LightsRun != SceneCueLightsRun.UntilNextCue)];

            if (hold.Temporary.Count > 0)
            {
                return;
            }
        }

        if (hold.Standing.Count == 0)
        {
            await RestoreAsync(hold);
            return;
        }

        await StopAllAsync(hold.Kiosk);

        HashSet<int> standingChannels = await ChannelsAsync(hold.Standing.Select(c => c.ItemId!.Value));
        await PutBackAsync(hold.Kiosk, hold.LevelsUnderTemporary, [.. hold.TemporaryChannels.Except(standingChannels)]);
        hold.TemporaryChannels = [];

        foreach ((Guid cue, string error) in await StartAsync(hold, hold.Standing))
        {
            logger.LogWarning("Lights cue {CueId} on client {ClientId} couldn't start again: {Error}", cue, hold.Kiosk, error);
        }
    }

    private async Task RestoreAsync(Hold hold)
    {
        hold.Busy = true;

        // A flash that's on carries on, and the lights from before the show are under it when it ends.
        await StopAsync(hold.Kiosk, [.. scenes.GetRunningSceneIds(hold.Kiosk).Except(Flashes(hold))]);
        await PutBackAsync(hold.Kiosk, hold.LevelsBefore, hold.Channels);
        Forget(hold);

        // Only what would still be running. One that plays through once has had its turn.
        foreach (RunningDmxScene before in hold.RunningBefore.Where(r => r.Loops && !r.IsMomentary))
        {
            TimeSpan? left = before.EndsAtUtc - DateTime.UtcNow;

            if (left is null || left > TimeSpan.Zero)
            {
                Result<bool> started = await scenes.StartSceneAsync(hold.Kiosk, before.SceneId, left);

                if (!started.IsSuccess)
                {
                    logger.LogWarning("DMX scene {SceneId} on client {ClientId} couldn't start again after a show: {Error}", before.SceneId, hold.Kiosk, started.Error);
                }
            }
        }

        logger.LogInformation("Put the lights on client {ClientId} back as they were before the show", hold.Kiosk);
    }

    private void Forget(Hold hold)
    {
        hold.Version++;
        hold.StopWatching?.Invoke();
        _holds.TryRemove(new KeyValuePair<Guid, Hold>(hold.Kiosk, hold));
    }

    private Task StopAllAsync(Guid kiosk) => StopAsync(kiosk, scenes.GetRunningSceneIds(kiosk));

    // Waits until they're gone: a momentary scene still has its channels to clear once it's told to stop.
    private async Task StopAsync(Guid kiosk, IReadOnlyCollection<Guid> ids)
    {
        foreach (Guid id in scenes.GetRunningSceneIds(kiosk).Where(ids.Contains))
        {
            scenes.StopScene(id);
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();

        while (scenes.GetRunningSceneIds(kiosk).Any(ids.Contains) && System.Diagnostics.Stopwatch.GetElapsedTime(started) < StopTimeout)
        {
            await Task.Delay(10);
        }
    }

    private async Task PutBackAsync(Guid kiosk, IReadOnlyDictionary<int, byte> levels, ImmutableHashSet<int> channels)
    {
        List<DmxChannel> batch = [.. channels.Where(levels.ContainsKey).Select(c => new DmxChannel { Address = c, Value = levels[c] })];

        if (batch.Count > 0)
        {
            await dmx.UpdateChannelValuesAsync(kiosk, batch);
        }
    }

    // Under a flash button held down right now: what it shows isn't how the lights were.
    private async Task<Dictionary<int, byte>> LevelsAsync(Guid kiosk)
    {
        Result<IEnumerable<DmxChannel>> levels = await dmx.GetLevelsUnderneathAsync(kiosk);

        return levels.Data?.ToDictionary(c => c.Address, c => c.Value) ?? [];
    }

    private async Task<HashSet<int>> ChannelsAsync(IEnumerable<Guid> sceneIds)
    {
        List<Guid> ids = [.. sceneIds.Distinct()];

        if (ids.Count == 0)
        {
            return [];
        }

        await using ApplicationDbContext ctx = await contextFactory.CreateDbContextAsync();

        return [.. await ctx.DmxSceneSteps
            .AsNoTracking()
            .TagWith("The channels some DMX scenes use, so a show can put them back afterwards")
            .TagWithCallSite()
            .Where(s => ids.Contains(s.SceneId))
            .SelectMany(s => s.ChannelValues)
            .Select(v => v.ChannelNumber)
            .Distinct()
            .ToListAsync()];
    }

    private async Task<IDisposable> EnterAsync(Guid kiosk)
    {
        SemaphoreSlim gate = _gates.GetOrAdd(kiosk, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        return new Exit(gate);
    }

    private sealed class Exit(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
