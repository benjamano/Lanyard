using System.Diagnostics;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Dmx;

public sealed class DmxSceneButtonService(
    IDbContextFactory<ApplicationDbContext> factory,
    IDmxSceneRunnerService runner,
    DmxScenePresses presses,
    IDashboardPressCheck check,
    ILogger<DmxSceneButtonService> logger) : IDmxSceneButtonService
{
    public const string NotAllowed = "You don't have permission to run lighting scenes.";
    public const string NotOnWidget = "That scene isn't on this widget any more.";
    public const string SceneGone = "That scene has been deleted.";
    public const string NoSteps = "That scene has no steps yet.";

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(1);

    private sealed record Lights(Guid KioskId, int CompanyId, List<Guid> SceneIds, int MomentarySeconds);

    public async Task<Result<SceneTiles>> GetTilesAsync(Guid kioskId, IReadOnlyList<Guid> sceneIds, int? companyId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

            string? kiosk = await ctx.Clients
                .AsNoTracking()
                .TagWith("Name of the kiosk a lighting scenes widget runs its scenes on")
                .TagWithCallSite()
                .Where(c => c.Id == kioskId && (companyId == null || c.CompanyId == companyId))
                .Select(c => c.Name)
                .FirstOrDefaultAsync();

            Dictionary<Guid, SceneTile> found = await ctx.DmxScenes
                .AsNoTracking()
                .TagWith("The scenes on a lighting scenes widget")
                .TagWithCallSite()
                .Where(s => sceneIds.Contains(s.Id) && s.IsActive && s.ClientId == kioskId && (companyId == null || s.CompanyId == companyId))
                .Select(s => new SceneTile(s.Id, s.Name, s.IsMomentary))
                .ToDictionaryAsync(s => s.SceneId);

            return Result<SceneTiles>.Ok(new SceneTiles(kiosk, [.. sceneIds.Select(id => found.GetValueOrDefault(id) ?? new SceneTile(id, null, false))]));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading the lighting scenes of a widget for client {ClientId}", kioskId);
            return Result<SceneTiles>.Fail("Couldn't load the scenes.");
        }
    }

    public List<RunningDmxScene> GetRunning(Guid kioskId) => runner.GetRunningScenes(kioskId);

    public IDisposable Watch(Guid kioskId, Action changed, Action<Guid> failed)
    {
        void Changed(Guid client, Guid scene)
        {
            if (client == kioskId)
            {
                changed();
            }
        }

        void Failed(Guid client, Guid scene, string reason)
        {
            if (client == kioskId)
            {
                failed(scene);
            }
        }

        runner.OnSceneStarted += Changed;
        runner.OnSceneStopped += Changed;
        runner.OnSceneFailed += Failed;

        return new Watching(() =>
        {
            runner.OnSceneStarted -= Changed;
            runner.OnSceneStopped -= Changed;
            runner.OnSceneFailed -= Failed;
        });
    }

    public async Task<bool> CanPressAsync(DashboardWidget widget, WidgetPress press) => await check.WhyNotAsync(widget, press, NotAllowed) is null;

    public async Task<Result<bool>> PressAsync(WidgetPress press, Guid sceneId, bool run)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            Result<Lights> allowed = await CheckAsync(ctx, press);

            if (allowed.Data is not Lights lights)
            {
                return Result<bool>.Fail(allowed.Error ?? NotOnWidget);
            }

            if (!lights.SceneIds.Contains(sceneId))
            {
                return Result<bool>.Fail(NotOnWidget);
            }

            using IDisposable held = await presses.EnterAsync(lights.KioskId);

            if (press.IsTap && presses.IsDoublePress(sceneId))
            {
                return Result<bool>.Ok(false);
            }

            if (!run)
            {
                // Only on this kiosk: a scene's id alone would stop it anywhere.
                if (runner.GetRunningSceneIds(lights.KioskId).Contains(sceneId))
                {
                    await StopAsync(lights.KioskId, [sceneId]);
                }

                return Result<bool>.Ok(true);
            }

            return await StartAsync(ctx, lights.KioskId, lights.CompanyId, sceneId, lights.MomentarySeconds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error pressing DMX scene {SceneId} on widget {WidgetId}", sceneId, press.WidgetId);
            return Result<bool>.Fail("That didn't work. Try again.");
        }
    }

    public async Task<Result<bool>> StopAllAsync(WidgetPress press)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            Result<Lights> allowed = await CheckAsync(ctx, press, all: true);

            if (allowed.Data is not Lights lights)
            {
                return Result<bool>.Fail(allowed.Error ?? NotOnWidget);
            }

            using IDisposable held = await presses.EnterAsync(lights.KioskId);

            List<Guid> running = runner.GetRunningSceneIds(lights.KioskId);
            Result<bool> stopped = runner.StopAllScenesForClient(lights.KioskId);
            await WaitForStopAsync(lights.KioskId, [.. running]);

            return stopped;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error stopping DMX scenes from widget {WidgetId}", press.WidgetId);
            return Result<bool>.Fail("That didn't work. Try again.");
        }
    }

    private async Task<Result<Lights>> CheckAsync(ApplicationDbContext ctx, WidgetPress press, bool all = false)
    {
        Result<PressedWidget> pressed = await check.CheckAsync(ctx, press, NotAllowed, IsForScenes, LightsOf);

        if (pressed.Data is not PressedWidget found)
        {
            return Result<Lights>.Fail(pressed.Error ?? NotOnWidget);
        }

        bool IsForScenes(DashboardWidget widget) => widget is LightingScenesWidget || (!all && widget is ButtonWidget { ActionType: ButtonActionType.RunLightingScene });

        if (LightsOf(found.Widget) is not Guid kioskId)
        {
            return Result<Lights>.Fail("This widget has no kiosk chosen.");
        }

        return Result<Lights>.Ok(found.Widget switch
        {
            LightingScenesWidget scenes => new Lights(kioskId, found.CompanyId, scenes.GetSceneIds(), scenes.MomentarySeconds),
            ButtonWidget button => new Lights(kioskId, found.CompanyId, button.DmxSceneId is Guid id ? [id] : [], button.MomentarySeconds ?? LightingScenesWidget.DefaultMomentarySeconds),
            _ => throw new InvalidOperationException($"{found.Widget.Type} widgets have no scenes.")
        });
    }

    private static Guid? LightsOf(DashboardWidget widget) => widget switch
    {
        LightingScenesWidget scenes => scenes.ClientId,
        ButtonWidget button => button.ClientId,
        _ => null
    };

    // Caller holds the kiosk's gate.
    private async Task<Result<bool>> StartAsync(ApplicationDbContext ctx, Guid kioskId, int companyId, Guid sceneId, int momentarySeconds)
    {
        var scene = await ctx.DmxScenes
            .AsNoTracking()
            .TagWith("The scene a button starts, if it's still one of the kiosk's")
            .TagWithCallSite()
            .Where(s => s.Id == sceneId && s.IsActive && s.ClientId == kioskId && s.CompanyId == companyId)
            .Select(s => new { s.IsMomentary, HasSteps = s.Steps.Any() })
            .FirstOrDefaultAsync();

        // Checked before anything is stopped to make way for it.
        if (scene is not { HasSteps: true })
        {
            return Result<bool>.Fail(scene is null ? SceneGone : NoSteps);
        }

        if (scene.IsMomentary)
        {
            int seconds = Math.Clamp(momentarySeconds, LightingScenesWidget.MinMomentarySeconds, LightingScenesWidget.MaxMomentarySeconds);
            return await runner.StartSceneAsync(kioskId, sceneId, TimeSpan.FromSeconds(seconds));
        }

        List<RunningDmxScene> running = runner.GetRunningScenes(kioskId);

        if (running.Any(r => r.SceneId == sceneId))
        {
            return Result<bool>.Ok(true);
        }

        await TakeOverAsync(ctx, kioskId, sceneId, [.. running.Where(r => !r.IsMomentary).Select(r => r.SceneId)]);

        return await runner.StartSceneAsync(kioskId, sceneId);
    }

    private async Task TakeOverAsync(ApplicationDbContext ctx, Guid kioskId, Guid sceneId, List<Guid> running)
    {
        if (running.Count == 0)
        {
            return;
        }

        var channels = await ctx.DmxSceneSteps
            .AsNoTracking()
            .TagWith("Channels of the scene a button starts and of the ones running, to stop those it shares a light with")
            .TagWithCallSite()
            .Where(s => s.SceneId == sceneId || running.Contains(s.SceneId))
            .SelectMany(s => s.ChannelValues, (s, v) => new { s.SceneId, v.ChannelNumber })
            .Distinct()
            .ToListAsync();

        HashSet<int> wanted = [.. channels.Where(c => c.SceneId == sceneId).Select(c => c.ChannelNumber)];
        HashSet<Guid> over = [.. channels.Where(c => c.SceneId != sceneId && wanted.Contains(c.ChannelNumber)).Select(c => c.SceneId)];

        await StopAsync(kioskId, over);
    }

    private async Task StopAsync(Guid kioskId, HashSet<Guid> stop)
    {
        foreach (Guid id in stop)
        {
            runner.StopScene(id);
        }

        await WaitForStopAsync(kioskId, stop);
    }

    // Until they're gone: a level one was in the middle of sending could land on top of the next scene,
    // and the next press would find it still running.
    private async Task WaitForStopAsync(Guid kioskId, HashSet<Guid> stopping)
    {
        long started = Stopwatch.GetTimestamp();

        while (runner.GetRunningSceneIds(kioskId).Any(stopping.Contains) && Stopwatch.GetElapsedTime(started) < StopTimeout)
        {
            await Task.Delay(10);
        }
    }

    private sealed class Watching(Action stop) : IDisposable
    {
        private Action? _stop = stop;

        public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
    }
}
