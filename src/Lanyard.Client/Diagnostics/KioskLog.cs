using System.IO;
using Lanyard.Client.Security;
using Lanyard.Shared.Diagnostics;
using Lanyard.Shared.Enum;
using Lanyard.Shared.Kiosk;
using Microsoft.Extensions.Logging;

namespace Lanyard.Client.Diagnostics;

/// <summary>
/// The kiosk's log on disk. Static because the most useful lines come from outside the logging set
/// up in <c>ClientServiceBootstrapper</c>: updates and start-up failures happen before it, and a
/// crash after it.
/// </summary>
public static class KioskLog
{
    private const string Category = "Lanyard.Client";

    // A crash or a restart mustn't be held up by a slow disk.
    private static readonly TimeSpan ClosingWait = TimeSpan.FromSeconds(1);

    private static readonly string UserFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static KioskLogWriter Writer { get; } = new(Path.Combine(ClientIdentity.DataDirectory, "logs"), prepareDirectory: KioskPrivateFolder.Create);

    private static readonly KioskExitNote ExitNote = new(Path.Combine(ClientIdentity.DataDirectory, "last-exit.txt"));

    /// <summary>Why the app stopped before this run, when the kiosk can tell.</summary>
    public static KioskLastExit? LastExit { get; private set; }

    /// <summary>Call just before closing on purpose, so the next run can say why it restarted.</summary>
    public static void Closing(KioskLastExit reason) => ExitNote.Leave(reason);

    /// <summary>Call if the app didn't close after all.</summary>
    public static void StayedOpen() => ExitNote.StayedOpen();

    /// <summary>Notes when the app closes or crashes, so the log says why it stopped as well as when.</summary>
    public static void Start(string? version)
    {
        LastExit = ExitNote.Begin();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ExitNote.Crashed();
            Add(LogLevel.Critical, Category, "The kiosk app crashed.", e.ExceptionObject?.ToString());
            Writer.Complete(ClosingWait);
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Closing(Environment.ExitCode == 0 ? KioskLastExit.Closed : KioskLastExit.Unexpected);
            Add(LogLevel.Information, Category, $"The kiosk app is closing (exit code {Environment.ExitCode}).");
            Writer.Complete(ClosingWait);
        };

        Add(LogLevel.Information, Category, $"The kiosk app started, version {version ?? "unknown"}. The PC has been on for {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\.hh\\:mm\\:ss}.");
    }

    /// <summary>For start-up code that runs before there is a logger: prints it, and keeps it.</summary>
    public static void Print(string message, LogLevel level = LogLevel.Information, Exception? exception = null)
    {
        Console.WriteLine(exception is null ? message : $"{message} {exception}");
        Add(level, Category, message, exception?.ToString());
    }

    /// <summary>Everything written goes through here, so nothing gets to the disk without being redacted.</summary>
    public static void Add(LogLevel level, string category, string message, string? exception = null) =>
        Writer.Add(DateTime.UtcNow, level.ToString(), category, Clean(message), exception is null ? null : Clean(exception));

    private static string Clean(string text)
    {
        // Read each time: a kiosk gets its credential after it has started. The Windows user's name
        // is often a person's, and is in every path.
        string redacted = LogRedactor.Redact(text, [Environment.GetEnvironmentVariable("LANYARD_CLIENT_SHARED_SECRET"), KioskCredentials.Current]);

        return UserFolder.Length == 0 ? redacted : redacted.Replace(UserFolder, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }
}
