using Lanyard.App.Components.Kiosk.SignIn;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Dmx;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;

namespace Lanyard.App.Components.Dashboards.Widgets;

/// <summary>What a widget that runs lighting scenes needs: what its scenes are doing, whether the kiosk is there, and pressing one.</summary>
public abstract class LightingSceneBase : ComponentBase, IDisposable
{
    [Inject]
    protected IDmxSceneButtonService Scenes { get; set; } = default!;

    [Inject]
    private IMusicPlayerService Player { get; set; } = default!;

    protected abstract DashboardWidget Shown { get; }

    protected abstract Guid? LightsKiosk { get; }

    protected abstract List<Guid> SceneIds { get; }

    private static readonly TimeSpan MessageFor = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReloadEvery = TimeSpan.FromMinutes(1);

    [Parameter]
    public bool AllowTrigger { get; set; } = true;

    // The dashboard's company: a kiosk screen runs signed out, with no company filter of its own.
    [Parameter]
    public int? CompanyId { get; set; }

    [CascadingParameter]
    public KioskScreen? Kiosk { get; set; }

    [CascadingParameter]
    public KioskWidgetAccess? Access { get; set; }

    protected SceneTiles _tiles = new(null, []);
    protected List<RunningDmxScene> _running = [];
    protected readonly HashSet<Guid> _failed = [];
    protected string? _loadedFor;
    protected bool _loadError;
    protected bool _canPress;
    protected bool _online;
    private bool _busy;
    private bool _disposed;
    protected string? _problem;
    private long _problemAt;

    private Guid? _watched;
    private IDisposable? _watching;
    private Timer? _tick;
    private long _loadedAt;

    protected WidgetPress Press => new(Shown.Id, Kiosk?.ClientId, Kiosk?.ViewerToken, Access?.Kiosk.Page);

    protected static string On(RunningDmxScene run) =>
        run.EndsAtUtc is DateTime ends ? $"On, {Seconds(Math.Max(1, (int)Math.Ceiling((ends - DateTime.UtcNow).TotalSeconds)))} left" : "On";

    protected static string Seconds(int count) => count == 1 ? "1 second" : $"{count} seconds";

    protected override void OnInitialized()
    {
        Player.OnNowPlayingChanged += OnKioskChanged;
        _tick = new Timer(_ => _ = InvokeAsync(TickAsync), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    protected override async Task OnParametersSetAsync()
    {
        Watch();
        Refresh();
        _canPress = AllowTrigger && await Scenes.CanPressAsync(Shown, Press);

        if (_loadedFor != LoadKey)
        {
            await LoadAsync();
        }
    }

    private string LoadKey => $"{LightsKiosk}|{string.Join(',', SceneIds)}|{CompanyId}";

    private void Watch()
    {
        if (_watched == LightsKiosk)
        {
            return;
        }

        _watching?.Dispose();
        _watched = LightsKiosk;
        _failed.Clear();
        _watching = _watched is Guid kiosk ? Scenes.Watch(kiosk, () => Redraw(() => { }), scene => Redraw(() => _failed.Add(scene))) : null;
    }

    private async Task LoadAsync()
    {
        string key = LoadKey;
        _loadedAt = Environment.TickCount64;

        if (LightsKiosk is not Guid kiosk)
        {
            return;
        }

        // An unsaved dashboard in the designer has no company yet (0), and whoever is designing it is signed in.
        Result<SceneTiles> tiles = await Scenes.GetTilesAsync(kiosk, SceneIds, CompanyId is > 0 ? CompanyId : null);

        // Changed in the designer meanwhile, and being loaded again.
        if (key != LoadKey)
        {
            return;
        }

        // Keeps what's showing if it couldn't, and tries again in a minute.
        _loadError = tiles.Data is null;
        _tiles = tiles.Data ?? _tiles;
        _loadedFor = _loadError ? _loadedFor : key;
    }

    private void Refresh()
    {
        _running = LightsKiosk is Guid kiosk ? Scenes.GetRunning(kiosk) : [];
        _online = LightsKiosk is Guid id && Player.GetSnapshot(id).IsConnected;
        _failed.RemoveWhere(id => _running.Exists(r => r.SceneId == id));
    }

    protected async Task PressAsync(SceneTile scene, bool run) => await DoAsync(
        () => Scenes.PressAsync(Press, scene.SceneId, run), $"{(run ? "Started" : "Stopped")} the lighting scene {scene.Name}");

    protected async Task DoAsync(Func<Task<Result<bool>>> act, string did)
    {
        if (_busy || !AllowTrigger)
        {
            return;
        }

        _busy = true;

        try
        {
            if (!await Access.AllowsAsync())
            {
                return;
            }

            Result<bool> result = await act();

            if (result.IsSuccess)
            {
                _problem = null;

                // False for the second half of a double press, which does nothing.
                if (result.Data)
                {
                    await Access.DidAsync(did);
                }
            }
            else
            {
                _problem = result.Error;
                _problemAt = Environment.TickCount64;

                // It may have been deleted or renamed since this was drawn.
                await LoadAsync();
            }

            Refresh();
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task TickAsync()
    {
        if (_disposed)
        {
            return;
        }

        bool redraw = _running.Exists(r => r.EndsAtUtc is not null);

        if (_problem is not null && Environment.TickCount64 - _problemAt > MessageFor.TotalMilliseconds)
        {
            _problem = null;
            redraw = true;
        }

        // Screens stay on for weeks, and scenes are renamed and deleted meanwhile.
        if (Environment.TickCount64 - _loadedAt > ReloadEvery.TotalMilliseconds)
        {
            await LoadAsync();
            redraw = true;
        }

        if (redraw && !_disposed)
        {
            StateHasChanged();
        }
    }

    private void OnKioskChanged(Guid kiosk)
    {
        // The music player hears every kiosk connect and drop, and a lot besides.
        if (kiosk == _watched && Player.GetSnapshot(kiosk).IsConnected != _online)
        {
            Redraw(() => { });
        }
    }

    private void Redraw(Action first) => _ = InvokeAsync(() =>
    {
        if (!_disposed)
        {
            first();
            Refresh();
            StateHasChanged();
        }
    });

    public void Dispose()
    {
        _disposed = true;
        Player.OnNowPlayingChanged -= OnKioskChanged;
        _watching?.Dispose();
        _tick?.Dispose();
    }
}
