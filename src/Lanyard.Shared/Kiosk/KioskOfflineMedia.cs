namespace Lanyard.Shared.Kiosk;

/// <summary>What a kiosk names a cached offline file, so the server's manifest and the cache agree.</summary>
public static class KioskOfflineMedia
{
    /// <summary>
    /// The file id plus an extension the player's browser goes by. Every video is .mp4, the name
    /// kiosks before 1.0.52 cached them under, so those don't download again (the browser reads
    /// the real format from the file itself).
    /// </summary>
    public static string FileName(Guid fileId, string? contentType)
    {
        string type = contentType?.Split(';')[0].Trim().ToLowerInvariant() ?? string.Empty;

        string extension = type switch
        {
            _ when type.StartsWith("video/", StringComparison.Ordinal) => ".mp4",
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" or "image/pjpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/svg+xml" => ".svg",
            "image/avif" => ".avif",
            "image/bmp" => ".bmp",
            _ => ".bin",
        };

        return $"{fileId:N}{extension}";
    }

    /// <summary>The file id a cached file name stands for, or null for anything else in the folder.</summary>
    public static Guid? FileIdOf(string fileName)
    {
        if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        int dot = fileName.IndexOf('.');
        string stem = dot < 0 ? fileName : fileName[..dot];

        return Guid.TryParseExact(stem, "N", out Guid id) ? id : null;
    }
}
