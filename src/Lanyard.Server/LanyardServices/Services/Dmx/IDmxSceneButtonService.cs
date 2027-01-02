using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Dmx;

/// <summary>Where something on a dashboard was pressed: which widget, and the kiosk screen it's on, if it's on one.</summary>
/// <param name="ViewerToken">The token the kiosk's window was opened with.</param>
/// <param name="Page">On a screen staff sign in on, its page. Used instead of the kiosk and token.</param>
/// <param name="IsTap">By hand, where a quick second press is an accident.</param>
public sealed record WidgetPress(Guid WidgetId, Guid? KioskId = null, string? ViewerToken = null, KioskPage? Page = null, bool IsTap = true)
{
    internal Guid? ScreenKioskId => Page?.Screen.ClientId ?? KioskId;
    internal string? ScreenToken => Page is null ? ViewerToken : Page.ViewerToken;
}

/// <param name="Name">Null when the scene has been deleted, or belongs to another kiosk.</param>
public sealed record SceneTile(Guid SceneId, string? Name, bool IsMomentary);

public sealed record SceneTiles(string? KioskName, List<SceneTile> Scenes);

/// <summary>
/// Lighting scenes from a button somebody presses once, rather than from the desk. The saved widget says
/// which scenes and which kiosk, never the press.
/// </summary>
public interface IDmxSceneButtonService
{
    /// <summary>What to draw, in the order asked for.</summary>
    /// <param name="companyId">The dashboard's company. Null for one that isn't saved yet.</param>
    Task<Result<SceneTiles>> GetTilesAsync(Guid kioskId, IReadOnlyList<Guid> sceneIds, int? companyId);

    /// <summary>Scenes running on the kiosk now, wherever they were started.</summary>
    List<RunningDmxScene> GetRunning(Guid kioskId);

    /// <summary>Called on whichever thread started or stopped a scene. Dispose to stop.</summary>
    /// <param name="failed">A scene stopped because of a problem.</param>
    IDisposable Watch(Guid kioskId, Action changed, Action<Guid> failed);

    /// <summary>For what to draw. <see cref="PressAsync"/> checks again.</summary>
    Task<bool> CanPressAsync(DashboardWidget widget, WidgetPress press);

    /// <summary>
    /// Starts a scene, or stops it. One that shares a channel with others takes over from them, unless it's
    /// momentary, which runs over the top and stops nothing. False for a double press, which does nothing.
    /// </summary>
    Task<Result<bool>> PressAsync(WidgetPress press, Guid sceneId, bool run);

    /// <summary>Stops every scene on the widget's kiosk, wherever it was started. The lights stay as they are.</summary>
    Task<Result<bool>> StopAllAsync(WidgetPress press);
}
