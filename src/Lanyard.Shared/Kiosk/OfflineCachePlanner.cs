using Lanyard.Shared.DTO;
using Lanyard.Shared.Projection;

namespace Lanyard.Shared.Kiosk;

/// <summary>
/// Works out which files a kiosk should keep for its offline manifest, given what's already on
/// disk and its cache limit. Pure, so the WPF client's cache just carries out the plan.
/// </summary>
public static class OfflineCachePlanner
{
    public sealed record CachePlan(
        IReadOnlyList<KioskOfflineMediaDTO> ToDownload,
        IReadOnlyList<Guid> Keep,
        IReadOnlyList<Guid> ToDelete,
        IReadOnlyList<Guid> DoesNotFit,
        long KeptBytes);

    /// <param name="cachedFiles">File id to size in bytes, for every file already on disk.</param>
    public static CachePlan Plan(KioskOfflineManifestDTO manifest, IReadOnlyDictionary<Guid, long> cachedFiles, long cacheLimitBytes)
    {
        List<KioskOfflineMediaDTO> toDownload = [];
        List<Guid> keep = [];
        List<Guid> doesNotFit = [];
        long keptBytes = 0;

        // Screen order, then scene order, so when space runs out it's the later files that miss out.
        foreach (KioskOfflineMediaDTO file in MediaFiles(manifest))
        {
            // A file on disk with the wrong size is a broken or half-written download: fetch it again.
            bool alreadyCached = cachedFiles.TryGetValue(file.FileId, out long cachedSize) && cachedSize == file.SizeBytes;

            if (keptBytes + file.SizeBytes > cacheLimitBytes)
            {
                doesNotFit.Add(file.FileId);
                continue;
            }

            keptBytes += file.SizeBytes;
            keep.Add(file.FileId);

            if (!alreadyCached)
            {
                toDownload.Add(file);
            }
        }

        // Anything on disk the manifest no longer needs (an edited or deleted scene), or that no
        // longer fits, goes.
        HashSet<Guid> keepSet = [.. keep];
        List<Guid> toDelete = [.. cachedFiles.Keys.Where(id => !keepSet.Contains(id))];

        return new CachePlan(toDownload, keep, toDelete, doesNotFit, keptBytes);
    }

    /// <summary>
    /// The files a manifest needs on disk, once each, in the order they first appear: its media
    /// list for the scene player, or each video step's video from a server older than that.
    /// </summary>
    public static IReadOnlyList<KioskOfflineMediaDTO> MediaFiles(KioskOfflineManifestDTO manifest)
    {
        if (manifest.Format >= KioskOfflineFormats.Scenes)
        {
            return [.. manifest.Media.DistinctBy(m => m.FileId)];
        }

        List<KioskOfflineMediaDTO> files = [];
        HashSet<Guid> seen = [];

        foreach (KioskOfflineStepDTO step in manifest.Displays.OrderBy(x => x.DisplayIndex).SelectMany(x => x.Steps))
        {
            if (step.VideoFileId is Guid id && seen.Add(id))
            {
                files.Add(new KioskOfflineMediaDTO { FileId = id, SizeBytes = step.VideoSizeBytes ?? 0, FileName = KioskOfflineMedia.FileName(id, "video/mp4") });
            }
        }

        return files;
    }

    /// <summary>
    /// The steps a screen can actually play from this cache: video steps whose file isn't cached
    /// are dropped, everything else is kept in order.
    /// </summary>
    public static List<KioskOfflineStepDTO> PlayableSteps(KioskOfflineDisplayDTO display, IReadOnlySet<Guid> cachedFileIds)
    {
        return [.. display.Steps.Where(step =>
            step.TemplateName != ProjectionTemplateNames.PlayVideo
            || (step.VideoFileId is Guid id && cachedFileIds.Contains(id)))];
    }

    /// <summary>
    /// The scenes a screen can actually play from this cache. A scene with a video that isn't
    /// cached is dropped (it may be waiting for that video to end), and so is one whose pictures
    /// were all it had. A missing picture in a scene with other things in it just leaves its slot
    /// empty. A held copy of a dropped scene goes with it (a scene that carries on a dropped
    /// scene's video just starts it afresh).
    /// </summary>
    public static List<KioskOfflineSceneDTO> PlayableScenes(KioskOfflineDisplayDTO display, IReadOnlySet<Guid> cachedFileIds)
    {
        List<KioskOfflineSceneDTO> playable = [];
        bool previousDropped = false;

        foreach (KioskOfflineSceneDTO scene in display.Scenes)
        {
            bool dropped = (previousDropped && scene.Hold) || !CanPlay(scene, cachedFileIds);

            if (!dropped)
            {
                playable.Add(scene);
            }

            previousDropped = dropped;
        }

        // The first scene can't hold or carry on from anything: nothing's on screen yet when it
        // starts. (On a repeat it would follow the last, but a held copy never comes first.)
        while (playable.Count > 0 && playable[0].Hold)
        {
            playable.RemoveAt(0);
        }

        return playable;
    }

    private static bool CanPlay(KioskOfflineSceneDTO scene, IReadOnlySet<Guid> cached)
    {
        if (scene.BackgroundVideoId is Guid background && !cached.Contains(background))
        {
            return false;
        }

        if (scene.Layers.Any(l => l.Kind == "video" && l.FileIds.Any(id => !cached.Contains(id))))
        {
            return false;
        }

        bool hadFiles = scene.BackgroundImageId is not null || scene.Layers.Any(l => l.FileIds.Count > 0);

        if (!hadFiles)
        {
            return true;
        }

        bool hasSomething = scene.BackgroundVideoId is not null
            || (scene.BackgroundImageId is Guid image && cached.Contains(image))
            || scene.Layers.Any(l => l.FileIds.Count == 0 || l.FileIds.Any(cached.Contains));

        return hasSomething;
    }
}
