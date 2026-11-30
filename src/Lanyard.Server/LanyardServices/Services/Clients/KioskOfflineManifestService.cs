using System.Security.Cryptography;
using System.Text.Json;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services;

/// <summary>
/// Builds the snapshot a kiosk caches for its offline fallback. The kiosk calls this with the
/// shared secret and no user, so the tenant filter is off (see TenantContext): every query here
/// is scoped to the kiosk's own company by hand.
/// </summary>
public class KioskOfflineManifestService(
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider timeProvider,
    IShowConversionService showConversion,
    ILogger<KioskOfflineManifestService> logger) : IKioskOfflineManifestService
{
    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<KioskOfflineManifestService> _logger = logger;

    public async Task<Result<KioskOfflineManifestDTO>> BuildManifestAsync(Guid clientId, CancellationToken cancellationToken = default)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync(cancellationToken);

            Client? client = await ctx.Clients
                .AsNoTracking()
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId, cancellationToken);

            if (client == null)
            {
                return Result<KioskOfflineManifestDTO>.Fail("Client not found.");
            }

            List<ClientProjectionSettings> settings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId && x.IsActive)
                .Where(x => x.ProjectionProgram != null && x.ProjectionProgram.IsActive && x.ProjectionProgram.CompanyId == client.CompanyId)
                .Where(x => x.Width != null && x.Height != null)
                .Include(x => x.ProjectionProgram)
                .OrderBy(x => x.DisplayIndex)
                .ThenBy(x => x.Id)
                .ToListAsync(cancellationToken);

            // What each show plays online: its published revision. A show that has never been
            // published has nothing to play offline either.
            HashSet<Guid> showIds = [.. settings.Select(x => x.ProjectionProgramId)];

            // A program that has never been converted into a show (it was made before shows, and
            // the startup sweep hasn't reached it) is converted now, as the runner would.
            List<Guid> unconverted = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWithCallSite()
                .Where(p => showIds.Contains(p.Id) && !p.Revisions.Any(r => r.IsActive))
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);

            foreach (Guid showId in unconverted)
            {
                await showConversion.EnsureConvertedAsync(showId, cancellationToken: cancellationToken);
            }

            Dictionary<Guid, List<ShowScene>> scenesByShow = (await ctx.ShowRevisions
                .AsNoTracking()
                .TagWithCallSite()
                .Where(r => showIds.Contains(r.ProjectionProgramId) && r.IsActive && r.State == ShowRevisionState.Published)
                .Include(r => r.Scenes.Where(s => s.IsActive))
                    .ThenInclude(s => s.Layers.Where(l => l.IsActive))
                .AsSplitQuery()
                .ToListAsync(cancellationToken))
                .ToDictionary(r => r.ProjectionProgramId, r => r.Scenes.OrderBy(s => s.SortOrder).ToList());

            Dictionary<Guid, FileMetadata> videos = await LoadVideosAsync(ctx, scenesByShow.Values.SelectMany(x => x), client.CompanyId, cancellationToken);

            // The kiosk opens one window per display and a later assignment replaces an earlier one,
            // so only the last assignment per display ever shows. Mirror that.
            List<KioskOfflineDisplayDTO> displays = [.. settings
                .GroupBy(x => x.DisplayIndex)
                .Select(g => BuildDisplay(g.Last(), scenesByShow.GetValueOrDefault(g.Last().ProjectionProgramId) ?? [], videos))];

            KioskOfflineManifestDTO manifest = new()
            {
                GeneratedUtc = _timeProvider.GetUtcNow().UtcDateTime,
                OfflineFallbackEnabled = client.OfflineFallbackEnabled,
                OfflineAfterSeconds = client.OfflineAfterSeconds,
                CacheLimitMb = client.ProjectionCacheLimitMb,
                Displays = displays,
            };

            manifest.ManifestVersion = ComputeVersion(manifest);

            return Result<KioskOfflineManifestDTO>.Ok(manifest);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build the offline manifest for client {ClientId}", clientId);
            return Result<KioskOfflineManifestDTO>.Fail($"Failed to build offline manifest: {ex.Message}");
        }
    }

    public async Task<Result<bool>> IsFileInManifestAsync(Guid clientId, Guid fileId, CancellationToken cancellationToken = default)
    {
        Result<KioskOfflineManifestDTO> manifest = await BuildManifestAsync(clientId, cancellationToken);

        if (!manifest.IsSuccess)
        {
            return Result<bool>.Fail(manifest.Error ?? "Failed to build offline manifest.");
        }

        bool referenced = manifest.Data!.Displays
            .SelectMany(x => x.Steps)
            .Any(x => x.VideoFileId == fileId);

        return Result<bool>.Ok(referenced);
    }

    private static async Task<Dictionary<Guid, FileMetadata>> LoadVideosAsync(ApplicationDbContext ctx, IEnumerable<ShowScene> scenes, int companyId, CancellationToken cancellationToken)
    {
        HashSet<Guid> fileIds = [.. scenes.Select(OfflineVideo).Where(x => x is not null).Select(x => x!.Value.FileId)];

        if (fileIds.Count == 0)
        {
            return [];
        }

        return await ctx.FileMetadata
            .AsNoTracking()
            .TagWithCallSite()
            .Where(x => fileIds.Contains(x.Id) && x.CompanyId == companyId && x.IsActive)
            .Where(x => x.ContentType != null && x.ContentType.StartsWith("video/"))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
    }

    private static KioskOfflineDisplayDTO BuildDisplay(ClientProjectionSettings setting, List<ShowScene> scenes, Dictionary<Guid, FileMetadata> videos)
    {
        ProjectionProgram program = setting.ProjectionProgram!;

        KioskOfflineDisplayDTO display = new()
        {
            DisplayIndex = setting.DisplayIndex,
            Width = setting.Width!.Value,
            Height = setting.Height!.Value,
            IsFullScreen = setting.IsFullScreen,
            IsBorderless = setting.IsBorderless,
            IsDarkTheme = setting.IsDarkTheme,
            RepeatInfinitely = setting.RepeatInfinitely,
            RepeatNumberOfTimes = setting.RepeatNumberOfTimes,
            ProgramId = program.Id,
            ProgramName = program.Name,
        };

        // What's on the offline screen before each scene: the last scene that made a step, so a held
        // copy after a scene left out offline isn't mistaken for a copy of that one.
        ShowScene? onScreen = null;

        for (int i = 0; i < scenes.Count; i++)
        {
            KioskOfflineStepDTO? offlineStep = BuildStep(scenes[i], onScreen, i, videos);

            if (offlineStep == null)
            {
                display.SkippedStepCount++;
                continue;
            }

            display.Steps.Add(offlineStep);
            onScreen = scenes[i];
        }

        return display;
    }

    /// <summary>
    /// A scene as one step of the offline player kiosks up to now have: text, or a video, or (for
    /// a held copy of the previous scene) a Delay that leaves it on screen. That player has no
    /// layouts, so a scene with both shows its video; dashboards, cameras and pictures need the
    /// server and are left out. Game waits are left out too, as the old Wait for Game step was.
    /// </summary>
    private static KioskOfflineStepDTO? BuildStep(ShowScene scene, ShowScene? previous, int index, Dictionary<Guid, FileMetadata> videos)
    {
        // Offline there are no game events to wait for, and nothing to check a scene's
        // "show only when…" conditions against, so neither kind plays.
        if (scene.AdvanceKind == SceneAdvanceKind.GameEvent || !string.IsNullOrWhiteSpace(scene.ConditionsJson))
        {
            return null;
        }

        KioskOfflineStepDTO offlineStep = new()
        {
            StepId = scene.Id,
            SortOrder = index,
            HoldForMilliseconds = scene.DurationMilliseconds,
        };

        if (IsHeldCopy(previous, scene))
        {
            offlineStep.TemplateName = ProjectionTemplateNames.Delay;
            return offlineStep;
        }

        if (OfflineVideo(scene) is (Guid fileId, int volume, bool loop))
        {
            // A missing, deleted or non-video file can't be cached, so the scene can't play offline.
            if (!videos.TryGetValue(fileId, out FileMetadata? file))
            {
                return null;
            }

            offlineStep.TemplateName = ProjectionTemplateNames.PlayVideo;
            offlineStep.VideoFileId = fileId;
            offlineStep.VideoSizeBytes = file.FileSize;

            // A "when the video ends" scene plays its video once; offline it keeps its set time.
            offlineStep.VideoShouldRepeat = loop && scene.AdvanceKind != SceneAdvanceKind.VideoEnds;
            offlineStep.VideoVolume = volume;
            return offlineStep;
        }

        if (OfflineText(scene) is string text)
        {
            offlineStep.TemplateName = ProjectionTemplateNames.ShowText;

            // Live data can't be resolved without the server, so offline each token shows its
            // fallback. Live values are deliberately kept out: they'd change ManifestVersion on
            // every new score and send the kiosk re-syncing.
            offlineStep.Text = text;
            return offlineStep;
        }

        return null;
    }

    /// <summary>
    /// A scene that carries on the previous one's video and shows exactly what it showed (an old
    /// Delay or Wait for Game step) just holds it on screen. One with content of its own is played
    /// as itself.
    /// </summary>
    private static bool IsHeldCopy(ShowScene? previous, ShowScene scene) =>
        ProjectionProgramRunnerService.ContinuesBackground(previous, scene)
        && previous!.Layout == scene.Layout
        && LayerContent(previous).SequenceEqual(LayerContent(scene));

    private static IEnumerable<(int Slot, SceneLayerKind Kind, string Settings)> LayerContent(ShowScene scene) =>
        scene.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot).Select(l => (l.Slot, l.Kind, l.SettingsJson));

    private static (Guid FileId, int Volume, bool Loop)? OfflineVideo(ShowScene scene)
    {
        if (scene.BackgroundKind == SceneBackgroundKind.Video && scene.BackgroundFileId is Guid background)
        {
            return (background, Math.Clamp(scene.BackgroundVolume, 0, 100), scene.BackgroundLoop);
        }

        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive && l.Kind == SceneLayerKind.Video).OrderBy(l => l.Slot))
        {
            VideoLayerSettings video = SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson);

            if (video.FileId is Guid fileId)
            {
                return (fileId, Math.Clamp(video.Volume, 0, 100), video.Loop);
            }
        }

        return null;
    }

    private static string? OfflineText(ShowScene scene)
    {
        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive).OrderBy(l => l.Slot))
        {
            switch (layer.Kind)
            {
                case SceneLayerKind.Text:
                    return Fallbacks(SceneLayerSettingsJson.Deserialize<TextLayerSettings>(layer.SettingsJson).Text);

                case SceneLayerKind.Title:
                    TitleLayerSettings title = SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(layer.SettingsJson);
                    string subtitle = Fallbacks(title.Subtitle);
                    return subtitle.Length == 0 ? Fallbacks(title.Title) : $"{Fallbacks(title.Title)}\n{subtitle}";
            }
        }

        return null;
    }

    private static string Fallbacks(string? text) =>
        ShowTokens.RenderFallbacks(text, key => ProjectionBindingCatalogue.Find(key)?.DefaultFallback);

    /// <summary>
    /// A hash of everything the kiosk would play or download. GeneratedUtc is left out so an
    /// unchanged program keeps the same version and the kiosk doesn't re-sync for nothing.
    /// </summary>
    public static string ComputeVersion(KioskOfflineManifestDTO manifest)
    {
        var content = new
        {
            manifest.OfflineFallbackEnabled,
            manifest.OfflineAfterSeconds,
            manifest.CacheLimitMb,
            manifest.Displays,
        };

        byte[] hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content));

        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
