using System.Diagnostics;

namespace Lanyard.Tests.VirtualKiosk;

// Where the kiosk keeps its files on this PC: who it is, its settings and its caches. It always uses
// the signed-in user's own folders, so the scenarios can't be given folders of their own - they have
// to empty the real ones. That's fine on a throwaway PC and would wipe a real kiosk, so nothing here
// touches a PC where the folders were made by anything but these tests.
internal static class KioskProfile
{
    private static readonly string Identity = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "lanyardClient");
    private static readonly string Marker = Path.Combine(Identity, "made-by-the-virtual-kiosk-tests.txt");

    // Where the kiosk keeps its log.
    public static readonly string Logs = Path.Combine(Identity, "logs");

    // Where it keeps the laser games it records by itself.
    public static readonly string LaserGames = Path.Combine(Identity, "laser-games");

    private static readonly string Songs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "LanyardCache");

    private static readonly string[] Folders =
    [
        Identity,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanyardClient"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanyardCache"),
        Songs,
        Path.Combine(Path.GetTempPath(), "LanyardKiosk")
    ];

    public const string ClientProcessName = "Lanyard.Client";

    // Refuses to go any further on a PC that's a real kiosk, or a developer's own one.
    public static void RequireSparePc()
    {
        if (Process.GetProcessesByName(ClientProcessName).Length > 0)
        {
            throw new VirtualKioskException("The Lanyard kiosk app is already running on this PC, so the virtual kiosk won't start.");
        }

        string? inUse = File.Exists(Marker) ? null : Folders.FirstOrDefault(Directory.Exists);

        if (inUse is not null)
        {
            throw new VirtualKioskException($"This PC already has a Lanyard kiosk set up ({inUse}). The virtual kiosk starts from an empty one each time and would wipe it, so it won't run here.");
        }
    }

    // A PC that has never run the kiosk app.
    public static void StartEmpty()
    {
        Delete();
        Directory.CreateDirectory(Identity);
        File.WriteAllText(Marker, "The virtual kiosk tests made this folder and will delete it.");
    }

    // How many songs the kiosk has a copy of, which is all it can play without the server.
    public static int SavedSongs() => Directory.Exists(Songs) ? Directory.GetFiles(Songs, "*.mp3").Length : 0;

    public static void Delete()
    {
        // The identity folder last: it holds the marker that says these are ours to delete.
        foreach (string folder in Folders.Reverse())
        {
            DeleteOnceUnlocked(folder);
        }
    }

    // The kiosk's browser takes a moment to let go of its files after it closes.
    private static void DeleteOnceUnlocked(string folder)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 40)
            {
                Thread.Sleep(250);
            }
        }
    }
}
