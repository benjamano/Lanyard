using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Clients;

public interface IKioskCameraCheck
{
    /// <summary>
    /// Whether each of a kiosk's cameras sends a picture. Reads every company's data, so the caller
    /// must already have checked the kiosk is theirs.
    /// </summary>
    Task<List<KioskSelfTestCheckDTO>> CheckAsync(Guid clientId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The self-test's camera part. It opens the camera the way a screen does, through the kiosk's own
/// video page, because the kiosk app opening it as well would take it away from a screen showing it.
/// It checks a frame arrived, not what is in it: a covered camera passes.
/// </summary>
public class KioskCameraCheck(
    IVideoStreamSignalingService video,
    ISystemDbContextFactory factory,
    ILogger<KioskCameraCheck> logger) : IKioskCameraCheck
{
    public const int MaxCameras = 4;

    private const int Width = 1280;
    private const int Height = 720;

    private const string Stopped = "stopped";

    /// <summary>To open the kiosk's video page and the camera. Settable for the tests.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>From the camera opening to its first frame.</summary>
    public TimeSpan PictureTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public async Task<List<KioskSelfTestCheckDTO>> CheckAsync(Guid clientId, CancellationToken cancellationToken = default)
    {
        (List<string> connected, List<string> used) = await CamerasAsync(clientId, cancellationToken);

        // The ones Lanyard shows, if there are any: a webcam nobody uses isn't a problem.
        List<string> cameras = [.. (used.Count > 0 ? used : connected).Take(MaxCameras)];

        if (cameras.Count == 0)
        {
            return [SelfTestRules.Check(SelfTestCheckKeys.CameraPicture, SelfTestOutcome.NotConfigured, null, "No camera is connected to this kiosk.")];
        }

        List<KioskSelfTestCheckDTO> checks = [];

        foreach (string camera in cameras)
        {
            // Not opened: the kiosk's page would open its default camera instead.
            checks.Add(connected.Contains(camera)
                ? await CheckAsync(clientId, camera, cancellationToken)
                : Fail(SelfTestCodes.CameraMissing, $"\"{camera}\" isn't connected."));
        }

        return checks;
    }

    private async Task<KioskSelfTestCheckDTO> CheckAsync(Guid clientId, string camera, CancellationToken cancellationToken)
    {
        FrameWaiter viewer = new();

        using CancellationTokenSource starting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<Result<Guid>> start = video.CreateStaffSessionAsync(clientId, camera, enableAudio: false, Width, Height, viewer, starting.Token);

        try
        {
            Result<Guid> session = await start.WaitAsync(StartTimeout, cancellationToken);

            if (!session.IsSuccess)
            {
                logger.LogWarning("The camera check couldn't open \"{Camera}\" on client {ClientId}: {Error}", camera, clientId, session.Error);

                return Fail(SelfTestCodes.CameraNotStarted, $"\"{camera}\" {WhyNot(session.Error)}");
            }

            string detail = await viewer.FirstFrame.WaitAsync(PictureTimeout, cancellationToken);

            return Judge(camera, detail);
        }
        catch (TimeoutException) when (start.IsCompleted)
        {
            return Fail(SelfTestCodes.NoPicture, $"\"{camera}\" opened, but no picture came in {PictureTimeout.TotalSeconds:0} seconds.");
        }
        catch (TimeoutException)
        {
            return Fail(SelfTestCodes.CameraNotStarted, $"\"{camera}\" didn't start in {StartTimeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            await starting.CancelAsync();

            // Always let go of the camera, even one that starts after this gave up on it.
            _ = EndAsync(start);
        }
    }

    // The signalling service's own words are for its log, but the browser's say what to look at.
    private static string WhyNot(string? error) => error switch
    {
        "Video publisher did not start on the source client." => "didn't start: the kiosk's video page didn't open.",
        "The video publisher is no longer reachable." => "didn't start: the kiosk's video page closed.",
        null or "" => "didn't start.",
        _ => $"didn't start: {error}"
    };

    private static KioskSelfTestCheckDTO Judge(string camera, string detail)
    {
        string frame = detail.Replace("first frame ", string.Empty);

        if (frame == Stopped)
        {
            return Fail(SelfTestCodes.NoPicture, $"\"{camera}\" opened, then stopped before a picture came.");
        }

        if (frame.StartsWith("unknown", StringComparison.Ordinal))
        {
            return SelfTestRules.Check(SelfTestCheckKeys.CameraPicture, SelfTestOutcome.Warn, SelfTestCodes.NoPicture,
                $"\"{camera}\" opened, but the kiosk can't tell whether a picture came.");
        }

        return frame.Length > 0 && char.IsDigit(frame[0])
            ? SelfTestRules.Check(SelfTestCheckKeys.CameraPicture, SelfTestOutcome.Pass, null, $"\"{camera}\", {frame.Split(' ')[0]}.")
            : Fail(SelfTestCodes.NoPicture, $"\"{camera}\" opened, but its picture couldn't be read.");
    }

    private async Task EndAsync(Task<Result<Guid>> start)
    {
        try
        {
            Result<Guid> session = await start;

            if (session.IsSuccess)
            {
                await video.EndSessionAsync(session.Data);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't end a camera check's video session");
        }
    }

    private async Task<(List<string> Connected, List<string> Used)> CamerasAsync(Guid clientId, CancellationToken cancellationToken)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync(cancellationToken);

        List<string> connected = await ctx.ClientAvailableVideoDevices
            .AsNoTracking()
            .TagWith("The cameras a kiosk has, for its self-test")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.IsActive && x.DeviceName != string.Empty)
            .OrderBy(x => x.DeviceName)
            .Select(x => x.DeviceName)
            .ToListAsync(cancellationToken);

        List<string?> onDashboards = await ctx.Set<LiveCaptureWidget>()
            .AsNoTracking()
            .TagWith("The cameras of a kiosk that dashboards show, for its self-test")
            .TagWithCallSite()
            .Where(x => x.ClientId == clientId && x.IsActive && x.Dashboard!.IsActive)
            .Select(x => x.DeviceName)
            .ToListAsync(cancellationToken);

        List<string> inShows = await ctx.ShowSceneLayers
            .AsNoTracking()
            .TagWith("Camera layers of a company's published shows, to see which name a kiosk's cameras, for its self-test")
            .TagWithCallSite()
            .Where(x => x.IsActive && x.Kind == SceneLayerKind.Camera
                && x.ShowScene!.IsActive && x.ShowScene.ShowRevision!.IsActive && x.ShowScene.ShowRevision.State == ShowRevisionState.Published
                && x.ShowScene.ShowRevision.ProjectionProgram!.IsActive
                && ctx.Clients.Any(c => c.Id == clientId && c.CompanyId == x.ShowScene.ShowRevision.ProjectionProgram.CompanyId))
            .Select(x => x.SettingsJson)
            .ToListAsync(cancellationToken);

        IEnumerable<string> shown = inShows
            .Select(x => SceneLayerSettingsJson.Deserialize<CameraLayerSettings>(x).VideoDevice)
            .Select(x => VideoDeviceParameterValue.TryParseRemote(x, out Guid source, out string name)
                ? source == clientId ? name : string.Empty
                // An older show names only the camera, on whichever kiosk plays it.
                : x is not null && connected.Contains(x) ? x : string.Empty);

        return ([.. connected.Distinct()], [.. onDashboards.OfType<string>().Concat(shown).Where(x => x.Length > 0).Distinct().Order()]);
    }

    private static KioskSelfTestCheckDTO Fail(string code, string detail) =>
        SelfTestRules.Check(SelfTestCheckKeys.CameraPicture, SelfTestOutcome.Fail, code, detail);

    // Watches for the first frame only. It never answers the picture it's offered.
    private sealed class FrameWaiter : IVideoViewerHandle
    {
        private readonly TaskCompletionSource<string> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> FirstFrame => _firstFrame.Task;

        public Task ReceiveOfferAsync(Guid sessionId, string sdpOffer) => Task.CompletedTask;
        public Task ReceiveIceCandidateAsync(Guid sessionId, string candidateJson) => Task.CompletedTask;

        public Task SessionEndedAsync(Guid sessionId, string? error)
        {
            _firstFrame.TrySetResult(Stopped);
            return Task.CompletedTask;
        }

        public Task FirstFrameAsync(Guid sessionId, string detail)
        {
            _firstFrame.TrySetResult(detail);
            return Task.CompletedTask;
        }
    }
}
