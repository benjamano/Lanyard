namespace Lanyard.Shared.Diagnostics;

public static class DiskSpace
{
    /// <summary>Free space on the drive this path is on, or null when that can't be told.</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));

            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
