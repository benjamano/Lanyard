using Lanyard.Shared.DTO;
using Lanyard.Shared.Kiosk;

namespace Lanyard.Client.ProjectionPrograms.Offline;

/// <summary>What the offline players can use from the cache: which files are on disk, and their names.</summary>
public sealed record OfflineMedia(int Format, IReadOnlySet<Guid> CachedFileIds, IReadOnlyDictionary<Guid, string> FileNames)
{
    public static OfflineMedia From(KioskOfflineManifestDTO manifest, IReadOnlySet<Guid> cachedFileIds) =>
        new(manifest.Format, cachedFileIds, OfflineCachePlanner.MediaFiles(manifest).ToDictionary(m => m.FileId, m => m.FileName));

    /// <summary>The player's address for each cached file, keyed by file id as the scenes have them.</summary>
    public Dictionary<string, string> Urls() =>
        FileNames
            .Where(x => CachedFileIds.Contains(x.Key))
            .ToDictionary(x => x.Key.ToString(), x => $"https://{ProjectionWindow.OfflineMediaHost}/{x.Value}");
}
