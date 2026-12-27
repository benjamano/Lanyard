using System.Security.Cryptography;
using System.Text.Json;
using Lanyard.Application.Services.Common;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.Projection;
using Lanyard.Shared.Projection.Shows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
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
    ILogger<KioskOfflineManifestService> logger,
    IMemoryCache? cache = null) : IKioskOfflineManifestService
{
    // A kiosk syncing asks for each of its files in turn (a slideshow can be dozens): the manifest
    // each request is checked against is built once and reused for a moment.
    private static readonly TimeSpan FileCheckCacheFor = TimeSpan.FromSeconds(30);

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
                .TagWith("The kiosk, for building its offline manifest")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == clientId, cancellationToken);

            if (client == null)
            {
                return Result<KioskOfflineManifestDTO>.Fail("Client not found.");
            }

            List<ClientProjectionSettings> settings = await ctx.ClientProjectionSettings
                .AsNoTracking()
                .TagWith("The kiosk's active display assignments with their shows, for the offline manifest")
                .TagWithCallSite()
                .Where(x => x.ClientId == clientId && x.IsActive)
                .Where(x => x.ProjectionProgram != null && x.ProjectionProgram.IsActive && x.ProjectionProgram.CompanyId == client.CompanyId)
                .Where(x => x.Width != null && x.Height != null)
                .Include(x => x.ProjectionProgram)
                .OrderBy(x => x.DisplayIndex)
                .ThenBy(x => x.Id)
                .ToListAsync(cancellationToken);

            // A saved show would skip the sign-in, so those screens only get something to cover them with.
            List<ClientProjectionSettings> signInScreens = [.. settings.Where(x => client.SignInEnabled && x.SignInMode != KioskSignInMode.Off)];
            settings = [.. settings.Except(signInScreens)];

            // What each show plays online: its published revision. A show that has never been
            // published has nothing to play offline either.
            HashSet<Guid> showIds = [.. settings.Select(x => x.ProjectionProgramId)];

            // A program that has never been converted into a show (it was made before shows, and
            // the startup sweep hasn't reached it) is converted now, as the runner would.
            List<Guid> unconverted = await ctx.ProjectionPrograms
                .AsNoTracking()
                .TagWith("Assigned shows with no revision yet, to convert them before building the offline manifest")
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
                .TagWith("Published revisions with scenes and layers of the assigned shows, for the offline manifest")
                .TagWithCallSite()
                .Where(r => showIds.Contains(r.ProjectionProgramId) && r.IsActive && r.State == ShowRevisionState.Published)
                .Include(r => r.Scenes.Where(s => s.IsActive))
                    .ThenInclude(s => s.Layers.Where(l => l.IsActive))
                .AsSplitQuery()
                .ToListAsync(cancellationToken))
                .ToDictionary(r => r.ProjectionProgramId, r => r.Scenes.OrderBy(s => s.SortOrder).ToList());

            Dictionary<Guid, FileMetadata> files = await LoadFilesAsync(ctx, scenesByShow.Values.SelectMany(x => x), client.CompanyId, cancellationToken);

            // The kiosk opens one window per display and a later assignment replaces an earlier one,
            // so only the last assignment per display ever shows. Mirror that.
            List<KioskOfflineDisplayDTO> displays = [.. settings
                .GroupBy(x => x.DisplayIndex)
                .Select(g => BuildDisplay(g.Last(), scenesByShow.GetValueOrDefault(g.Last().ProjectionProgramId) ?? [], files))];

            KioskOfflineManifestDTO manifest = new()
            {
                GeneratedUtc = _timeProvider.GetUtcNow().UtcDateTime,
                OfflineFallbackEnabled = client.OfflineFallbackEnabled,
                OfflineAfterSeconds = client.OfflineAfterSeconds,
                CacheLimitMb = client.ProjectionCacheLimitMb,
                Displays = displays,
                SignInScreens = [.. signInScreens.GroupBy(x => x.DisplayIndex).Select(g => BuildCover(g.Last()))],
                Format = KioskOfflineFormats.Scenes,
                Media = MediaList(displays, files),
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
        string cacheKey = $"kiosk-offline-files:{clientId:N}";

        if (cache?.TryGetValue(cacheKey, out HashSet<Guid>? files) == true && files is not null && files.Contains(fileId))
        {
            return Result<bool>.Ok(true);
        }

        Result<KioskOfflineManifestDTO> manifest = await BuildManifestAsync(clientId, cancellationToken);

        if (!manifest.IsSuccess)
        {
            return Result<bool>.Fail(manifest.Error ?? "Failed to build offline manifest.");
        }

        // Only what's allowed is cached, so a file just added to a show is still found by a fresh build.
        cache?.Set(cacheKey, new HashSet<Guid>([
            .. manifest.Data!.Displays.SelectMany(x => x.Steps).Select(x => x.VideoFileId).OfType<Guid>(),
            .. manifest.Data.Media.Select(x => x.FileId)]), FileCheckCacheFor);

        bool referenced = manifest.Data!.Displays.SelectMany(x => x.Steps).Any(x => x.VideoFileId == fileId)
            || manifest.Data.Media.Any(x => x.FileId == fileId);

        return Result<bool>.Ok(referenced);
    }

    // Every file the scenes use, of the company's that are still there. Whether each is the right
    // kind (a video where a video goes) is checked where it's used.
    private static async Task<Dictionary<Guid, FileMetadata>> LoadFilesAsync(ApplicationDbContext ctx, IEnumerable<ShowScene> scenes, int companyId, CancellationToken cancellationToken)
    {
        HashSet<Guid> fileIds = ShowValidator.ReferencedIds(scenes).FileIds;

        if (fileIds.Count == 0)
        {
            return [];
        }

        return await ctx.FileMetadata
            .AsNoTracking()
            .TagWith("Files the offline shows use, for the offline manifest media list")
            .TagWithCallSite()
            .Where(x => fileIds.Contains(x.Id) && x.CompanyId == companyId && x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);
    }

    private static bool IsVideo(Dictionary<Guid, FileMetadata> files, Guid id) =>
        files.TryGetValue(id, out FileMetadata? file) && file.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsImage(Dictionary<Guid, FileMetadata> files, Guid id) =>
        files.TryGetValue(id, out FileMetadata? file) && file.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    // Each file once, in screen then scene order.
    private static List<KioskOfflineMediaDTO> MediaList(List<KioskOfflineDisplayDTO> displays, Dictionary<Guid, FileMetadata> files)
    {
        List<KioskOfflineMediaDTO> media = [];
        HashSet<Guid> seen = [];

        foreach (KioskOfflineSceneDTO scene in displays.OrderBy(d => d.DisplayIndex).SelectMany(d => d.Scenes))
        {
            IEnumerable<Guid?> ids = [scene.BackgroundVideoId, scene.BackgroundImageId, .. scene.Layers.SelectMany(l => l.FileIds).Select(id => (Guid?)id)];

            foreach (Guid id in ids.OfType<Guid>())
            {
                if (seen.Add(id) && files.TryGetValue(id, out FileMetadata? file))
                {
                    media.Add(new KioskOfflineMediaDTO { FileId = id, SizeBytes = file.FileSize, FileName = KioskOfflineMedia.FileName(id, file.ContentType) });
                }
            }
        }

        return media;
    }

    // For a kiosk that starts without the server: its sign-in page, which covers itself, never opened.
    private static KioskOfflineDisplayDTO BuildCover(ClientProjectionSettings setting) => new()
    {
        DisplayIndex = setting.DisplayIndex,
        Width = setting.Width!.Value,
        Height = setting.Height!.Value,
        IsFullScreen = setting.IsFullScreen,
        IsBorderless = setting.IsBorderless,
        IsDarkTheme = setting.IsDarkTheme,
        RepeatInfinitely = true,
        ProgramId = setting.ProjectionProgramId,
        ProgramName = setting.ProjectionProgram!.Name,
        Scenes =
        [
            new KioskOfflineSceneDTO
            {
                SceneId = setting.Id,
                Name = "Can't reach Lanyard",
                DurationMilliseconds = (int)TimeSpan.FromHours(1).TotalMilliseconds,
                Layers = [new KioskOfflineLayerDTO { Kind = "text", Size = "small", Text = "Can't reach Lanyard\nReconnecting…" }]
            }
        ]
    };

    private static KioskOfflineDisplayDTO BuildDisplay(ClientProjectionSettings setting, List<ShowScene> scenes, Dictionary<Guid, FileMetadata> files)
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
            KioskOfflineStepDTO? offlineStep = BuildStep(scenes[i], onScreen, i, files);

            if (offlineStep == null)
            {
                display.SkippedStepCount++;
                continue;
            }

            display.Steps.Add(offlineStep);
            onScreen = scenes[i];
        }

        // The scene player's version, worked out the same way but on its own: it can show more
        // scenes than the steps can, so what's on screen before each one can differ.
        ShowScene? shown = null;

        foreach (ShowScene scene in scenes)
        {
            KioskOfflineSceneDTO? offlineScene = BuildScene(scene, shown, files);

            if (offlineScene != null)
            {
                display.Scenes.Add(offlineScene);
                shown = scene;
            }
        }

        return display;
    }

    /// <summary>
    /// A scene as the kiosk's scene player draws it. Left out when it needs the server (a game to
    /// wait for, conditions to check), or when everything in it does (only dashboards and cameras).
    /// Dashboards and cameras are dropped from a scene that has other things in it, leaving their
    /// slot empty. Files that are gone, or aren't the kind the slot needs, are left out the same way.
    /// </summary>
    private static KioskOfflineSceneDTO? BuildScene(ShowScene scene, ShowScene? previous, Dictionary<Guid, FileMetadata> files)
    {
        if (scene.AdvanceKind == SceneAdvanceKind.GameEvent || !string.IsNullOrWhiteSpace(scene.ConditionsJson))
        {
            return null;
        }

        Guid? advanceVideo = scene.AdvanceKind == SceneAdvanceKind.VideoEnds ? ShowValidator.FindAdvanceVideo(scene) : null;

        KioskOfflineSceneDTO offline = new()
        {
            SceneId = scene.Id,
            Name = scene.Name ?? string.Empty,
            Layout = SceneLayouts.CssName(scene.Layout),
            DurationMilliseconds = scene.DurationMilliseconds,
            Transition = scene.Transition switch
            {
                SceneTransition.Fade => "fade",
                SceneTransition.Slide => "slide",
                SceneTransition.Zoom => "zoom",
                _ => "cut",
            },
            TransitionMilliseconds = scene.TransitionMilliseconds,
            Hold = IsHeldCopy(previous, scene),
            ContinueBackground = ProjectionProgramRunnerService.ContinuesBackground(previous, scene),
            HasBackground = scene.BackgroundKind != SceneBackgroundKind.None,
            BackgroundColour = scene.BackgroundKind != SceneBackgroundKind.None && IsHexColour(scene.BackgroundColour) ? scene.BackgroundColour : null,
        };

        if (scene.BackgroundKind == SceneBackgroundKind.Image && scene.BackgroundFileId is Guid image && IsImage(files, image))
        {
            offline.BackgroundImageId = image;
        }
        else if (scene.BackgroundKind == SceneBackgroundKind.Video && scene.BackgroundFileId is Guid video)
        {
            // A video background that's gone can't be shown, and a scene that waits for it can't end.
            if (!IsVideo(files, video))
            {
                return null;
            }

            offline.BackgroundVideoId = video;
            offline.BackgroundVolume = Math.Clamp(scene.BackgroundVolume, 0, 100);
            offline.BackgroundReportsEnd = advanceVideo == video;
            offline.BackgroundLoop = scene.BackgroundLoop && !offline.BackgroundReportsEnd;
        }

        bool droppedAny = false;

        foreach (ShowSceneLayer layer in scene.Layers.Where(l => l.IsActive && SceneLayouts.IsValidSlot(scene.Layout, l.Slot)).OrderBy(l => l.Slot))
        {
            KioskOfflineLayerDTO? offlineLayer = BuildLayer(layer, files);

            if (offlineLayer == null)
            {
                droppedAny = true;
                continue;
            }

            // Only the first video that the scene waits for reports its end, as online.
            if (offlineLayer.Kind == "video" && advanceVideo is Guid wanted && offlineLayer.FileIds[0] == wanted
                && !offline.BackgroundReportsEnd && !offline.Layers.Any(l => l.ReportsEnd))
            {
                offlineLayer.ReportsEnd = true;
                offlineLayer.Loop = false;
            }

            offline.Layers.Add(offlineLayer);
        }

        offline.UntilVideoEnds = offline.BackgroundReportsEnd || offline.Layers.Any(l => l.ReportsEnd);

        // Waits for a video that's gone: there'd be nothing to end it.
        if (advanceVideo is not null && !offline.UntilVideoEnds)
        {
            return null;
        }

        // Everything in it needs the server: an empty screen would be no use.
        if (droppedAny && offline.Layers.Count == 0 && offline.BackgroundImageId is null && offline.BackgroundVideoId is null)
        {
            return null;
        }

        return offline;
    }

    private static KioskOfflineLayerDTO? BuildLayer(ShowSceneLayer layer, Dictionary<Guid, FileMetadata> files)
    {
        KioskOfflineLayerDTO offline = new() { Slot = layer.Slot };

        switch (layer.Kind)
        {
            case SceneLayerKind.Text:
                TextLayerSettings text = SceneLayerSettingsJson.Deserialize<TextLayerSettings>(layer.SettingsJson);
                offline.Kind = "text";
                offline.Text = Fallbacks(text.Text);
                offline.Size = text.Size.ToString().ToLowerInvariant();
                offline.Align = AlignName(text.Align);
                offline.Colour = Colour(text.Colour);
                return offline;

            case SceneLayerKind.Title:
                TitleLayerSettings title = SceneLayerSettingsJson.Deserialize<TitleLayerSettings>(layer.SettingsJson);
                offline.Kind = "title";
                offline.Text = Fallbacks(title.Title);
                offline.Subtitle = string.IsNullOrWhiteSpace(title.Subtitle) ? null : Fallbacks(title.Subtitle);
                offline.Align = AlignName(title.Align);
                offline.Colour = Colour(title.Colour);
                return offline;

            case SceneLayerKind.Image:
                ImageLayerSettings picture = SceneLayerSettingsJson.Deserialize<ImageLayerSettings>(layer.SettingsJson);

                if (picture.FileId is not Guid pictureId || !IsImage(files, pictureId))
                {
                    return null;
                }

                offline.Kind = "image";
                offline.FileIds = [pictureId];
                offline.Fit = FitName(picture.Fit);
                return offline;

            case SceneLayerKind.Video:
                VideoLayerSettings video = SceneLayerSettingsJson.Deserialize<VideoLayerSettings>(layer.SettingsJson);

                if (video.FileId is not Guid videoId || !IsVideo(files, videoId))
                {
                    return null;
                }

                offline.Kind = "video";
                offline.FileIds = [videoId];
                offline.Fit = FitName(video.Fit);
                offline.Volume = Math.Clamp(video.Volume, 0, 100);
                offline.Loop = video.Loop;
                return offline;

            case SceneLayerKind.Clock:
                ClockLayerSettings clock = SceneLayerSettingsJson.Deserialize<ClockLayerSettings>(layer.SettingsJson);
                offline.Kind = "clock";
                offline.Text = string.IsNullOrWhiteSpace(clock.Label) ? null : Fallbacks(clock.Label);
                offline.ClockFormat = clock.Format switch
                {
                    SceneClockFormat.TimeWithSeconds => "seconds",
                    SceneClockFormat.DateAndTime => "date",
                    _ => "time",
                };
                offline.Align = AlignName(clock.Align);
                offline.Colour = Colour(clock.Colour);
                return offline;

            case SceneLayerKind.Countdown:
                CountdownLayerSettings countdown = SceneLayerSettingsJson.Deserialize<CountdownLayerSettings>(layer.SettingsJson);
                offline.Kind = "countdown";
                offline.Text = string.IsNullOrWhiteSpace(countdown.Label) ? null : Fallbacks(countdown.Label);
                offline.CountdownTarget = countdown.Target.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                offline.DoneText = Fallbacks(countdown.DoneText);
                offline.Align = AlignName(countdown.Align);
                offline.Colour = Colour(countdown.Colour);
                return offline;

            case SceneLayerKind.QrCode:
                QrCodeLayerSettings qr = SceneLayerSettingsJson.Deserialize<QrCodeLayerSettings>(layer.SettingsJson);
                offline.Kind = "qr";
                offline.Text = string.IsNullOrWhiteSpace(qr.Caption) ? null : Fallbacks(qr.Caption);

                if (Uri.TryCreate(qr.Url?.Trim(), UriKind.Absolute, out Uri? uri) && uri.Scheme is "https" or "http")
                {
                    offline.Image = QrCodeDataUri.Create(uri.ToString());
                }

                return offline.Image is null && offline.Text is null ? null : offline;

            case SceneLayerKind.Slideshow:
                SlideshowLayerSettings slides = SceneLayerSettingsJson.Deserialize<SlideshowLayerSettings>(layer.SettingsJson);
                List<Guid> pictures = [.. (slides.FileIds ?? []).Where(id => IsImage(files, id))];

                if (pictures.Count == 0)
                {
                    return null;
                }

                offline.Kind = "slideshow";
                offline.FileIds = pictures;
                offline.Fit = FitName(slides.Fit);
                offline.SecondsEach = Math.Clamp(slides.SecondsEach, 2, 600);
                return offline;

            // Dashboards and cameras need the server.
            default:
                return null;
        }
    }

    private static string AlignName(SceneTextAlign align) => align switch
    {
        SceneTextAlign.Left => "left",
        SceneTextAlign.Right => "right",
        _ => "centre",
    };

    private static string FitName(SceneImageFit fit) => fit == SceneImageFit.Contain ? "contain" : "cover";

    private static string? Colour(string? colour) => IsHexColour(colour) ? colour : null;

    // Only ever a validated #rrggbb, but checked again as the player puts it in a style.
    private static bool IsHexColour(string? colour) =>
        colour is { Length: 7 } && colour[0] == '#' && colour.Skip(1).All(Uri.IsHexDigit);

    /// <summary>
    /// A scene as one step of the offline player kiosks up to now have: text, or a video, or (for
    /// a held copy of the previous scene) a Delay that leaves it on screen. That player has no
    /// layouts, so a scene with both shows its video; dashboards, cameras and pictures need the
    /// server and are left out. Game waits are left out too, as the old Wait for Game step was.
    /// </summary>
    private static KioskOfflineStepDTO? BuildStep(ShowScene scene, ShowScene? previous, int index, Dictionary<Guid, FileMetadata> files)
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
            if (!IsVideo(files, fileId))
            {
                return null;
            }

            FileMetadata file = files[fileId];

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
            manifest.SignInScreens,
            manifest.Format,
            manifest.Media,
        };

        byte[] hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content));

        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
