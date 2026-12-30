using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lanyard.Tests.VirtualKiosk;

// The kiosk app itself, started the way a venue PC starts it, with what it prints captured.
internal sealed class KioskProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly nint _job;

    public LineLog Output { get; }
    public int Id { get; }

    private KioskProcess(Process process, nint job, LineLog output)
    {
        _process = process;
        _job = job;
        Output = output;
        Id = process.Id;
    }

    public static KioskProcess Start(string program, Uri server, LineLog output, IReadOnlyDictionary<string, string>? settings = null)
    {
        ProcessStartInfo start = new(program)
        {
            WorkingDirectory = Path.GetDirectoryName(program)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // Not a developer's settings, nor the ones VirtualKioskServer set for itself.
        foreach (string name in start.Environment.Keys.Where(IsNotForTheKiosk).ToList())
        {
            start.Environment.Remove(name);
        }

        start.Environment["LANYARD_SERVER_URL"] = server.GetLeftPart(UriPartial.Authority);

        // Otherwise it would add itself to this PC's start-up programs.
        start.Environment["LANYARD_CLIENT_SKIP_ADDING_WATCHDOG_STARTUP_TASK"] = "true";

        foreach ((string name, string value) in settings ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        Process process = new() { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AddLine(output, e.Data);
        process.ErrorDataReceived += (_, e) => AddLine(output, e.Data);
        process.Exited += (_, _) => output.End($"The kiosk app closed (exit code {process.ExitCode})");

        nint job = CreateJobThatClosesItsPrograms();

        process.Start();
        AssignProcessToJobObject(job, process.Handle);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        return new KioskProcess(process, job, output);
    }

    // As when the power goes: no chance to say goodbye. Takes the browser windows with it.
    public async Task KillAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await KillAsync();
        }
        finally
        {
            CloseHandle(_job);
            _process.Dispose();
        }
    }

    private static bool IsNotForTheKiosk(string variable) =>
        variable.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)
        || variable.StartsWith("LANYARD_", StringComparison.OrdinalIgnoreCase)
        || variable.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase)
        || variable.Equals("DOTNET_ENVIRONMENT", StringComparison.OrdinalIgnoreCase);

    private static void AddLine(LineLog output, string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            output.Add(line);
        }
    }

    // A kiosk covers the whole screen. If the test run is stopped half way, Windows closes everything
    // in this job with it, rather than leave that on a developer's PC.
    private static nint CreateJobThatClosesItsPrograms()
    {
        nint job = CreateJobObject(0, null);

        JobLimits limits = new() { LimitFlags = 0x2000 };
        SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>());

        return job;
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, of which only the flags are used.
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint security, string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int kind, ref JobLimits limits, uint size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
