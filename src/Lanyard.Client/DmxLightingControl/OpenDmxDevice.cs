using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FTD2XX_NET;
using Lanyard.Shared.Dmx;
using Lanyard.Shared.Kiosk;
using Microsoft.Extensions.Logging;

/// <summary>
/// Wraps the ENTTEC Open DMX USB device (FTDI-based). The frame buffer, the 40 Hz frame thread,
/// idempotent open and unplug recovery live in <see cref="DmxFrameOutput"/> (Lanyard.Shared, unit
/// tested); this class only adapts the FTDI driver to it.
/// </summary>
public class OpenDmxDevice : IDisposable
{
    // FTD2XX_NET's FTDI constructor can hang indefinitely on some machines/sessions (its
    // internal WinForms-based device-notification setup never completes) rather than fail
    // fast when no compatible device/driver context is available. Constructing it off-thread
    // with a timeout means a bad environment degrades DMX to "unavailable" instead of hanging
    // the whole client's startup/reconnect.
    private static readonly TimeSpan FtdiConstructTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger<OpenDmxDevice> _logger;
    private readonly DmxFrameOutput _output;

    private readonly object _ftdiLock = new();
    private FTDI? _ftdi;

    // The one construction attempt. A timed-out attempt is kept and checked again later rather
    // than abandoned and replaced: each replacement used to leak another hung thread and cost
    // every caller (including the SignalR settings handler) another 5 s wait.
    private Task<FTDI>? _ftdiConstruction;
    private bool _ftdiFailed;

    // Whether the FTDI driver was there the last time it was looked for (see TryGetFtdi), so a
    // change is logged once rather than on every look.
    private bool? _driverFound;

    // The driver has been seen never to answer this. It mustn't hold _ftdiLock meanwhile, which
    // reopening the port also needs.
    private readonly OneAtATime<FTDI.FT_DEVICE_INFO_NODE[]?> _deviceListing;

    private bool _disposed;

    public OpenDmxDevice(ILogger<OpenDmxDevice> logger)
    {
        _logger = logger;
        _deviceListing = new OneAtATime<FTDI.FT_DEVICE_INFO_NODE[]?>(ReadDeviceNodes);
        _output = new DmxFrameOutput(
            () => new FtdiDmxPort(GetFtdiOrThrow()),
            message => _logger.LogWarning("{DmxMessage}", message));
    }

    public long FramesWritten => _output.FramesWritten;

    /// <summary>The failure from the most recent frame, or null when it went out whole.</summary>
    public string? LastWriteError => _output.LastWriteError;

    /// <summary>When a frame with any channel above zero last went out; null if none has since the port opened.</summary>
    public DateTime? LastNonZeroFrameUtc => _output.LastNonZeroFrameUtc;

    public bool IsOpen => _output.IsOpen;

    /// <summary>True while frames are reaching the interface; see <see cref="DmxFrameOutput.IsSending"/>.</summary>
    public bool IsSending => _output.IsSending;

    private FTDI GetFtdiOrThrow() =>
        TryGetFtdi(out FTDI ftdi) ? ftdi : throw new InvalidOperationException("The FTDI driver interface isn't available.");

    private bool TryGetFtdi(out FTDI ftdi)
    {
        lock (_ftdiLock)
        {
            if (_ftdi != null)
            {
                ftdi = _ftdi;
                return true;
            }

            if (_ftdiFailed)
            {
                ftdi = null!;
                return false;
            }

            if (_ftdiConstruction is null)
            {
                // On a PC without the FTDI driver, FTD2XX_NET's constructor puts up two message
                // boxes ("Attempting to load FTD2XX.DLL from..." and "Failed to load FTD2XX.DLL"),
                // in front of whatever the kiosk is showing, and waits for somebody to press OK.
                // So the driver is looked for first and the constructor is left alone until it is
                // there. Looked for again on every call: it's cheap, and DMX then starts working
                // without a restart once the driver has been installed.
                bool driverFound = FtdiDriver.TryLoad();

                if (driverFound != _driverFound)
                {
                    if (!driverFound)
                    {
                        _logger.LogWarning("The FTDI driver (FTD2XX.DLL) isn't installed on this PC, so DMX is unavailable until it is.");
                    }
                    else if (_driverFound == false)
                    {
                        _logger.LogInformation("The FTDI driver (FTD2XX.DLL) is installed now; DMX is available.");
                    }

                    _driverFound = driverFound;
                }

                if (!driverFound)
                {
                    ftdi = null!;
                    return false;
                }

                _ftdiConstruction = Task.Run(() => new FTDI());
            }
        }

        try
        {
            if (!_ftdiConstruction.Wait(FtdiConstructTimeout))
            {
                _logger.LogWarning("Timed out constructing the FTDI driver interface after {Timeout}s. DMX is unavailable until it finishes.", FtdiConstructTimeout.TotalSeconds);
                ftdi = null!;
                return false;
            }

            lock (_ftdiLock)
            {
                _ftdi = _ftdiConstruction.Result;
                ftdi = _ftdi;
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to construct the FTDI driver interface. DMX is unavailable for this session.");

            lock (_ftdiLock)
            {
                _ftdiFailed = true;
            }

            ftdi = null!;
            return false;
        }
    }

    /// <summary>
    /// Drives the device at the given FTDI index (default 0). Safe to call again with the same
    /// index - the server re-sends DMX settings on every reconnect - and it does nothing then.
    /// False when the device wouldn't open; it keeps retrying in the background.
    /// </summary>
    public bool Open(uint deviceIndex = 0) => _output.Open(deviceIndex);

    /// <summary>Sets a channel value (channels are 1-512; others are ignored).</summary>
    public void SetChannel(int channel, byte value) => _output.SetChannel(channel, value);

    /// <summary>Applies many channels at once. Returns how many were outside 1-512 and skipped.</summary>
    public int SetChannels(IEnumerable<(int Channel, byte Value)> channels) => _output.SetChannels(channels);

    /// <summary>Replaces all 512 channels (index 0 = channel 1).</summary>
    public void SetUniverse(byte[] values) => _output.SetUniverse(values);

    /// <summary>Clears all 512 channels to zero.</summary>
    public void ClearAll() => _output.ClearAll();

    /// <summary>
    /// Turns every channel to full for <paramref name="duration"/>, then puts the frame back as it
    /// was. Values the server sends meanwhile are kept and win once the flash ends.
    /// </summary>
    public Task FlashAsync(TimeSpan duration) => _output.FlashAsync(duration);

    /// <summary>
    /// The FTDI devices plugged in, without opening any, so it is safe while the port is in use.
    /// Null when the driver itself can't be loaded. May never finish, if the driver doesn't answer.
    /// </summary>
    public async Task<List<(int Index, string? Description, string? SerialNumber)>?> ListDevicesAsync()
    {
        FTDI.FT_DEVICE_INFO_NODE[]? nodes = await _deviceListing.RunAsync();

        // A device this process already has open reports blank strings; it is still there.
        return nodes?.Select((node, index) => (index, (string?)node?.Description, (string?)node?.SerialNumber)).ToList();
    }

    // Null when the driver can't be loaded.
    private FTDI.FT_DEVICE_INFO_NODE[]? ReadDeviceNodes()
    {
        if (!TryGetFtdi(out FTDI ftdi))
        {
            return null;
        }

        uint count = 0;

        if (ftdi.GetNumberOfDevices(ref count) != FTDI.FT_STATUS.FT_OK || count == 0)
        {
            return [];
        }

        FTDI.FT_DEVICE_INFO_NODE[] found = new FTDI.FT_DEVICE_INFO_NODE[count];

        return ftdi.GetDeviceList(found) == FTDI.FT_STATUS.FT_OK ? found : [];
    }

    public void Close() => _output.Close();

    /// <summary>
    /// Device names for the server's device list. The server matches saved devices by name, so the
    /// format is unchanged ("FTDI Device {id}"), but the id now comes from each device's own entry
    /// in the device list. It used to be read with GetDeviceID on a handle that wasn't open, which
    /// reported the same (or a bogus) id for every device. May never finish, if the driver doesn't answer.
    /// </summary>
    public async Task<List<string>> GetAvailableDevicesAsync()
    {
        List<string> devices = [];

        foreach (FTDI.FT_DEVICE_INFO_NODE? node in await _deviceListing.RunAsync() ?? [])
        {
            string name = $"FTDI Device {node?.ID ?? 0}";

            // Two identical interfaces share an id; keep their names apart.
            int sameName = devices.Count(d => d == name || d.StartsWith(name + " #", StringComparison.Ordinal));
            devices.Add(sameName == 0 ? name : $"{name} #{sameName + 1}");
        }

        return devices;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _output.Dispose();
            _disposed = true;
        }
    }

    /// <summary>
    /// Loads the FTDI driver's library from the two places FTD2XX_NET's constructor looks for it,
    /// in the same order: wherever Windows finds it by name (the driver's installer puts it in
    /// System32), then the folder FTD2XX_NET.dll is in. Once loaded it stays loaded, so the
    /// constructor's own load by name finds it too.
    /// </summary>
    private static class FtdiDriver
    {
        private const string FileName = "FTD2XX.DLL";

        public static bool TryLoad()
        {
            if (LoadLibraryW(FileName) != IntPtr.Zero)
            {
                return true;
            }

            string? folder = Path.GetDirectoryName(typeof(FTDI).Assembly.Location);

            return !string.IsNullOrEmpty(folder) && LoadLibraryW(Path.Combine(folder, FileName)) != IntPtr.Zero;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string fileName);
    }

    /// <summary>The FTDI driver as a <see cref="IDmxPort"/>. Never throws; returns the failing status.</summary>
    private sealed class FtdiDmxPort(FTDI ftdi) : IDmxPort
    {
        // DMX512 wants a break of at least 92 us and a mark-after-break of at least 12 us. Each
        // SetBreak call is itself a USB round trip, so these spins only top up short ones. A spin,
        // not Thread.Sleep(1), which is 15.6 ms at Windows' default timer resolution.
        private static readonly TimeSpan BreakTime = TimeSpan.FromMicroseconds(150);
        private static readonly TimeSpan MarkAfterBreakTime = TimeSpan.FromMicroseconds(20);

        public string? Open(uint deviceIndex)
        {
            try
            {
                FTDI.FT_STATUS status = ftdi.OpenByIndex(deviceIndex);

                if (status != FTDI.FT_STATUS.FT_OK)
                {
                    return $"status {status} (is the Open DMX USB connected and its driver installed?)";
                }

                // DMX512 standard: 250 kbaud, 8 data bits, 2 stop bits, no parity, no flow control
                return Check("set baud rate", ftdi.SetBaudRate(250000))
                    ?? Check("set data characteristics", ftdi.SetDataCharacteristics(FTDI.FT_DATA_BITS.FT_BITS_8, FTDI.FT_STOP_BITS.FT_STOP_BITS_2, FTDI.FT_PARITY.FT_PARITY_NONE))
                    ?? Check("set flow control", ftdi.SetFlowControl(FTDI.FT_FLOW_CONTROL.FT_FLOW_NONE, 0, 0))
                    ?? Check("clear RTS", ftdi.SetRTS(false))
                    ?? Check("clear DTR", ftdi.SetDTR(false))
                    ?? Check("purge", ftdi.Purge((uint)(FTDI.FT_PURGE.FT_PURGE_RX | FTDI.FT_PURGE.FT_PURGE_TX)));
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public string? SendBreak()
        {
            try
            {
                string? error = Check("start break", ftdi.SetBreak(true));

                if (error != null)
                {
                    return error;
                }

                Spin(BreakTime);

                error = Check("end break", ftdi.SetBreak(false));
                Spin(MarkAfterBreakTime);

                return error;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public string? Write(byte[] frame)
        {
            try
            {
                uint written = 0;
                FTDI.FT_STATUS status = ftdi.Write(frame, frame.Length, ref written);

                return status != FTDI.FT_STATUS.FT_OK
                    ? $"status {status}"
                    : written != frame.Length ? $"only {written} of {frame.Length} bytes written" : null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public void Close()
        {
            try
            {
                if (ftdi.IsOpen)
                {
                    ftdi.Close();
                }
            }
            catch
            {
                // Unplugged mid-close; nothing left to release.
            }
        }

        private static string? Check(string what, FTDI.FT_STATUS status) =>
            status == FTDI.FT_STATUS.FT_OK ? null : $"{what}: status {status}";

        private static void Spin(TimeSpan duration)
        {
            long start = Stopwatch.GetTimestamp();

            while (Stopwatch.GetElapsedTime(start) < duration)
            {
                Thread.SpinWait(20);
            }
        }
    }
}
