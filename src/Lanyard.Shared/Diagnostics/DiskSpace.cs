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

    /// <summary>
    /// Deletes files, oldest first, until there's enough free space, but only if deleting them would be
    /// enough: when something else has filled the disk, the history is worth more than the little room it
    /// takes. False when the disk is still short. Free space that can't be told counts as enough.
    /// </summary>
    public static bool MakeRoom(IReadOnlyCollection<string> oldestFirst, Func<long?> freeBytes, long minimumFreeBytes)
    {
        bool IsShort() => freeBytes() < minimumFreeBytes;

        if (freeBytes() is not long free || free >= minimumFreeBytes)
        {
            return true;
        }

        if (oldestFirst.Sum(LengthOf) < minimumFreeBytes - free)
        {
            return false;
        }

        foreach (string path in oldestFirst)
        {
            TryDelete(path);

            if (!IsShort())
            {
                return true;
            }
        }

        return !IsShort();
    }

    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next tidy-up.
            return false;
        }
    }

    public static long LengthOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }
}
