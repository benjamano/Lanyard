using Lanyard.Infrastructure.DTO.ZoneScoreboard;
using Lanyard.Shared.LaserGame;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.History;
using Lanyard.Shared.LaserGame.Pipeline;
using Microsoft.Extensions.Logging;
using PacketDotNet;
using SharpPcap;
using System.Net;
using System.Net.NetworkInformation;

namespace Lanyard.Client.PacketSniffing;

public class PacketSniffer(ILogger<PacketSniffer> logger, ILaserPacketPipeline pipeline, IGameStateService gameState, ILaserGameRecorder games) : IPacketSniffer
{
    // Parsed once when settings arrive, so each packet is matched without building strings.
    // Replaced whole rather than mutated, because the capture thread reads them.
    private volatile IPAddress[] _sourceIps = [IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.0.11"), IPAddress.Parse("192.168.2.42")];
    private volatile IPAddress? _destinationIp = IPAddress.Parse("192.168.0.255");

    private readonly ILogger<PacketSniffer> _logger = logger;
    private readonly ILaserPacketPipeline _pipeline = pipeline;

    // The server resends ReceiveZoneScoreboardSettings on every OnConnectedAsync, so this
    // runs again on every reconnect. Without tracking the active device, OnPacketArrival
    // gets a duplicate += subscription (CaptureDeviceList.Instance returns the same cached
    // device object) and the capture is reopened, so after N reconnects every real packet
    // is processed and republished N times.
    private volatile ILiveDevice? _activeDevice;
    private volatile bool _isConfigured;

    private readonly object _startLock = new();
    private bool _promiscuous;

    public bool IsConfigured => _isConfigured;
    public bool IsCapturing => _activeDevice != null;

    // Ticks rather than DateTime? so the capture thread can write them without a lock.
    private long _captureStartedTicks;
    private long _lastPacketTicks;
    private long _lastGamePacketTicks;

    public string? PreferredMacAddress { get; private set; }

    /// <summary>The BPF filter Npcap is applying, or null when every packet is captured.</summary>
    public string? CaptureFilter { get; private set; }

    /// <summary>The zone scoreboard settings last received, for the header of a recording.</summary>
    public ZoneScoreboardSettingsDTO? CurrentSettings { get; private set; }

    // Read on the capture thread for every game packet, so swapped whole rather than locked.
    private volatile LaserCaptureRecorder? _recorder;

    public void AttachRecorder(LaserCaptureRecorder? recorder) => _recorder = recorder;
    public string? ActiveDeviceName => _activeDevice?.Name;
    public DateTime? CaptureStartedUtc => FromTicks(ref _captureStartedTicks);
    public DateTime? LastPacketUtc => FromTicks(ref _lastPacketTicks);
    public DateTime? LastGamePacketUtc => FromTicks(ref _lastGamePacketTicks);

    private static DateTime? FromTicks(ref long ticks)
    {
        long value = Interlocked.Read(ref ticks);

        return value == 0 ? null : new DateTime(value, DateTimeKind.Utc);
    }

    public Task StartSniffingAsync(ZoneScoreboardSettingsDTO settings)
    {
        // Settings arrive on every connect and whenever an Admin saves them, possibly at once.
        lock (_startLock)
        {
            StartSniffing(settings);
        }

        return Task.CompletedTask;
    }

    private void StartSniffing(ZoneScoreboardSettingsDTO settings)
    {
        _isConfigured = true;
        PreferredMacAddress = settings.PreferredDeviceMacAddress;
        CurrentSettings = settings;

        CaptureDeviceList devices;

        try
        {
            devices = CaptureDeviceList.Instance;
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            // Npcap isn't installed, e.g. on a developer's PC. Nothing can be captured, but the
            // kiosk carries on, and recordings can still be replayed.
            _logger.LogWarning("Npcap isn't installed, so no laser game packets can be captured: {Error}", ex.Message);

            return;
        }

        if (devices.Any() == false)
        {
            _logger.LogWarning("0 usable Packet Sniffing Devices were found!");

            return;
        }

        ApplyAddressFilter(settings);

        string? captureFilter = null;

        if (settings.UseCaptureFilter)
        {
            captureFilter = CaptureFilterBuilder.Build([settings.SourceIp], settings.DestinationIp);

            if (captureFilter == null)
            {
                _logger.LogWarning("The capture filter is on but the source/destination IPs ({SourceIp} / {DestinationIp}) can't make one; capturing everything instead.", settings.SourceIp, settings.DestinationIp);
            }
        }

        PhysicalAddress.TryParse(settings.PreferredDeviceMacAddress, out PhysicalAddress? preferedInterfaceMacAddress);

        ILiveDevice? device = preferedInterfaceMacAddress == null
            ? null
            : devices.FirstOrDefault(x => preferedInterfaceMacAddress.Equals(x.MacAddress));

        if (device == null && devices.Any())
        {
            _logger.LogWarning("Could not find the Prefered Interface with the MAC Address: {PreferedInterfaceMacAddress}, defaulting to first entry.", settings.PreferredDeviceMacAddress);

            device = devices.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.MacAddress?.ToString()) == false)!;
        }
        else if (device == null)
        {
            _logger.LogError("Could not find any interfaces to sniff!");
            return;
        }

        // The filter can change on a running capture; promiscuous mode only when the card is opened.
        if (ReferenceEquals(_activeDevice, device) && _promiscuous == settings.PromiscuousCapture)
        {
            ApplyCaptureFilter(device, captureFilter);

            _logger.LogInformation("Packet sniffer already running on {DeviceName}; re-applied filter settings without reopening.", device.Name);
            return;
        }

        if (_activeDevice != null)
        {
            _activeDevice.OnPacketArrival -= OnPacketArrival;

            try
            {
                _activeDevice.StopCapture();
                _activeDevice.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error closing previous packet sniffing device {DeviceName}.", _activeDevice.Name);
            }

            _activeDevice = null;
        }

        device.OnPacketArrival += OnPacketArrival;

        device.Open(new DeviceConfiguration
        {
            Mode = settings.PromiscuousCapture ? DeviceModes.Promiscuous : DeviceModes.None,
            ReadTimeout = 1000
        });

        _promiscuous = settings.PromiscuousCapture;

        ApplyCaptureFilter(device, captureFilter);

        _logger.LogInformation("Started Packet Sniffer on device: {DeviceName} with MAC Address: {MacAddress}, promiscuous: {Promiscuous}", device.Name, device.MacAddress, settings.PromiscuousCapture);

        device.StartCapture();

        Interlocked.Exchange(ref _captureStartedTicks, DateTime.UtcNow.Ticks);
        _activeDevice = device;
    }

    private void ApplyCaptureFilter(ILiveDevice device, string? captureFilter)
    {
        try
        {
            // An empty filter captures everything, which is how the kiosk always worked.
            device.Filter = captureFilter ?? string.Empty;
            CaptureFilter = captureFilter;

            if (captureFilter != null)
            {
                _logger.LogInformation("Capture filter applied on {DeviceName}: {CaptureFilter}", device.Name, captureFilter);
            }
        }
        catch (Exception ex)
        {
            // Never let a filter Npcap won't take blind the kiosk: fall back to capturing everything.
            _logger.LogWarning(ex, "Npcap rejected the capture filter {CaptureFilter}; capturing everything instead.", captureFilter);

            try
            {
                device.Filter = string.Empty;
            }
            catch (Exception clearEx)
            {
                _logger.LogWarning(clearEx, "Couldn't clear the capture filter on {DeviceName}.", device.Name);
            }

            CaptureFilter = null;
        }
    }

    private void ApplyAddressFilter(ZoneScoreboardSettingsDTO settings)
    {
        if (IPAddress.TryParse(settings.SourceIp, out IPAddress? sourceIp))
        {
            _sourceIps = [sourceIp];
        }
        else
        {
            _logger.LogWarning("The zone scoreboard source IP {SourceIp} isn't a valid address; no game packets will match.", settings.SourceIp);
            _sourceIps = [];
        }

        // A missing destination never matched before either, so keep it that way rather than
        // suddenly accepting the source's traffic to anywhere.
        _destinationIp = IPAddress.TryParse(settings.DestinationIp, out IPAddress? destinationIp) ? destinationIp : null;

        if (_destinationIp == null)
        {
            _logger.LogWarning("The zone scoreboard destination IP {DestinationIp} isn't a valid address; no game packets will match.", settings.DestinationIp);
        }
    }

    // Runs on SharpPcap's capture thread, one packet at a time. Packets are handled here rather
    // than on the thread pool so they reach the game state in the order the control box sent them:
    // a game start or end handled out of order would publish the wrong status edge.
    private void OnPacketArrival(object sender, PacketCapture e)
    {
        Interlocked.Exchange(ref _lastPacketTicks, DateTime.UtcNow.Ticks);

        try
        {
            RawCapture raw = e.GetPacket();
            Packet packet = Packet.ParsePacket(raw.LinkLayerType, raw.Data);

            UdpPacket? udpPacket = packet.Extract<UdpPacket>();

            if (udpPacket?.ParentPacket is not IPPacket ipPacket || !IsGamePacket(ipPacket))
            {
                return;
            }

            Interlocked.Exchange(ref _lastGamePacketTicks, DateTime.UtcNow.Ticks);

            byte[] rawBytes = udpPacket.PayloadData;

            if (rawBytes == null || rawBytes.Length == 0)
            {
                return;
            }

            // Before the game state sees it, so a recording keeps exactly what arrived. A no-op
            // (one volatile read) when nothing is recording.
            _recorder?.TryRecord(raw.Timeval.Date, ipPacket.SourceAddress, ipPacket.DestinationAddress, rawBytes);

            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("Game packet from {Source} to {Destination}: {Payload}", ipPacket.SourceAddress, ipPacket.DestinationAddress, System.Text.Encoding.Latin1.GetString(rawBytes));
            }

            try
            {
                _pipeline.Process(LaserPacketSource.Live, rawBytes);
            }
            finally
            {
                // After the game state has seen it, which is what says a game is on. A replay's game isn't one.
                games.Add(raw.Timeval.Date, ipPacket.SourceAddress, ipPacket.DestinationAddress, rawBytes,
                    inGame: gameState.Source == LaserPacketSource.Live && gameState.GetGameStatus() == GameStatus.InGame);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occured handling a packet.");
        }
    }

    private bool IsGamePacket(IPPacket ipPacket)
    {
        IPAddress? destinationIp = _destinationIp;

        if (destinationIp == null || !destinationIp.Equals(ipPacket.DestinationAddress))
        {
            return false;
        }

        foreach (IPAddress sourceIp in _sourceIps)
        {
            if (sourceIp.Equals(ipPacket.SourceAddress))
            {
                return true;
            }
        }

        return false;
    }
}
