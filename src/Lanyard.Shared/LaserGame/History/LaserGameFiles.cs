using System.Globalization;
using Lanyard.Shared.LaserGame.Capture;

namespace Lanyard.Shared.LaserGame.History;

/// <summary>
/// The games a kiosk records by itself: one <see cref="LaserCaptureFormat"/> file each, named by when the
/// game started. Kept apart from the recordings people make, which are uploaded and then deleted.
/// </summary>
public static class LaserGameFiles
{
    public const int KeepDays = 14;

    private const string Prefix = "game-";
    private const string IdFormat = "yyyyMMdd-HHmmss";

    public static string IdFor(DateTime startedUtc) => startedUtc.ToString(IdFormat, CultureInfo.InvariantCulture);

    /// <summary>False for anything that isn't an id, so one can never be used to reach another file.</summary>
    public static bool TryParseId(string? id, out DateTime startedUtc) =>
        DateTime.TryParseExact(id, IdFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out startedUtc);

    public static string PathFor(string directory, DateTime startedUtc) =>
        Path.Combine(directory, Prefix + IdFor(startedUtc) + LaserCaptureFormat.FileExtension);

    /// <summary>The games in the folder, oldest first. Anything else in there is left out.</summary>
    public static List<(DateTime StartedUtc, string Path)> List(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        List<(DateTime StartedUtc, string Path)> files = [];

        foreach (string path in Directory.EnumerateFiles(directory, Prefix + "*" + LaserCaptureFormat.FileExtension))
        {
            if (TryParseId(Path.GetFileNameWithoutExtension(path)[Prefix.Length..], out DateTime startedUtc))
            {
                files.Add((startedUtc, path));
            }
        }

        return [.. files.OrderBy(x => x.StartedUtc)];
    }
}
