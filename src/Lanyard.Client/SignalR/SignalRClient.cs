using Lanyard.Client.Diagnostics;
using Lanyard.Client.Enrolment;
using Lanyard.Shared.Enum;
using Lanyard.Client.Security;
using Lanyard.Shared.Contracts;
using Lanyard.Shared.Kiosk;
using Lanyard.Shared.SignalR;
using Lanyard.Shared.DTO;
using AutoUpdater = Lanyard.Client.AutoUpdate.AutoUpdate;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using Lanyard.Client.SignalR;
using System.Net.Http;
using System.Net.WebSockets;
using System.Windows.Forms;
using Microsoft.AspNetCore;
using System.Net.NetworkInformation;
using Lanyard.Infrastructure.DTO.ZoneScoreboard;
using Lanyard.Client.PacketSniffing;
using DirectShowLib;
using Lanyard.Infrastructure.DTO.VideoDevices;
using Lanyard.Client.Identify;
using Microsoft.Win32;
using Lanyard.Shared.LaserGame.Pipeline;

public class SignalRClient : ISignalRClient
{
    private HubConnection? _connection;
    private readonly ILogger<ISignalRClient> _logger;
    private readonly DmxController _dmxController;
    private readonly IMusicPlayer _musicPlayer;
    private readonly IGameStateService _gameStateService;
    private readonly KioskStatusReport _status;

    private bool _isConnected = false;

    // Screens are re-sent when Windows reports a display change, so a monitor plugged in or
    // unplugged while connected doesn't leave the server's screen list stale until a reconnect.
    private static readonly TimeSpan DisplayChangeDebounce = TimeSpan.FromSeconds(2);
    private int _watchingDisplayChanges;
    private CancellationTokenSource? _displayChangeDebounce;

    public SignalRClient(ILogger<ISignalRClient> logger, DmxController dmxController, IMusicPlayer musicPlayer, IGameStateService gameStateService)
    {
        _logger = logger;
        _dmxController = dmxController;
        _musicPlayer = musicPlayer;
        _gameStateService = gameStateService;

        _status = new KioskStatusReport(
            SendMusicPlayerStatusToServer,
            [
                new("the list of screens", SendAvailableScreensToServer),
                new("the list of audio devices", SendAvailableAudioDevicesToServer),
                new("the list of DMX devices", SendAvailableDmxDevicesToServer),
                new("the list of network cards", SendAvailableNetworkInterfacesToServer),
                new("the laser game's status", SendZoneScoreboardStatusToServer),
                new("the list of video devices", SendAvailableVideoDevicesToServer),
            ],
            () => MusicStatusSent?.Invoke(),
            logger);
    }

    public async Task Connect(List<Action<HubConnection>> registrations)
    {
        WatchDisplayChanges();

        string serverUrl = Environment.GetEnvironmentVariable("LANYARD_SERVER_URL")! + "/websocket";
        string clientId = Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID")!;
        bool allowInsecureSsl = ShouldAllowInsecureSsl();

        // The kiosk's own credential goes in the Authorization header (AccessTokenProvider, in
        // BuildConnection), never the URL. Only a kiosk still on the old shared secret puts that
        // in the query string, as every kiosk did before 1.0.43.
        string? legacySecret = KioskCredentials.Current is null ? KioskCredentials.LegacySecret : null;

        string secretQuery = legacySecret is null
            ? string.Empty
            : $"&{ClientConnectionQuery.Secret}={Uri.EscapeDataString(legacySecret)}";

        // Lets the server show which build each kiosk runs. Left off entirely for a dev build
        // that isn't a Velopack install, so the server keeps "unknown" rather than a fake value.
        string? clientVersion = AutoUpdater.GetCurrentVersion();
        string versionQuery = string.IsNullOrWhiteSpace(clientVersion)
            ? string.Empty
            : $"&{ClientConnectionQuery.ClientVersion}={Uri.EscapeDataString(clientVersion)}";

        // dmxBatch=1 tells the server this client handles "ReceiveDmxChannelValues". Clients
        // older than 1.0.40 don't send it, and the server falls back to one message per channel.
        string url = serverUrl + $"?{ClientConnectionQuery.ClientId}={clientId}{secretQuery}&{ClientConnectionQuery.DmxBatch}=1&{ClientConnectionQuery.DmxFrame}=1{versionQuery}";

        _logger.LogInformation("Waiting 5 seconds to start the SignalR connection.");

        _logger.LogInformation("Connecting to SignalR server at {ServerUrl} with client ID {ClientId}", serverUrl, clientId);

        if (allowInsecureSsl && serverUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("LANYARD_CLIENT_ALLOW_INSECURE_SSL is enabled. TLS certificate validation is disabled for the SignalR connection.");
        }

        await Task.Delay(ConnectRetryDelay.Initial);

        // Never throws: a kiosk that can't reach the server must keep running (and keep trying),
        // not fall through to App's fatal-startup Environment.Exit. Previously only
        // HttpRequestException was caught, so a negotiate timeout or WebSocket fault killed the process.
        int failedAttempts = 0;

        while (_isConnected == false)
        {
            bool unauthorized = false;

            try
            {
                HubConnection? previous = _connection;

                _connection = BuildConnection(url, allowInsecureSsl, registrations);

                if (previous != null)
                {
                    // A prior failed attempt built a HubConnection that's being replaced -
                    // dispose it so it isn't leaked during connect/retry storms.
                    await previous.DisposeAsync();
                }

                await _connection.StartAsync();

                SetConnected(true);

                await SendStatus();
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                unauthorized = true;

                await HandleRejectedAsync(clientId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Error initializing SignalR connection: {ExceptionType}: {Message}", ex.GetType().Name, ex.Message);

                if (ex.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("TLS certificate validation failed. For LAN/dev testing, either set LANYARD_SERVER_URL to http://<server-ip>:5096 or set LANYARD_CLIENT_ALLOW_INSECURE_SSL=true on trusted networks.");
                }
            }

            if (_isConnected)
            {
                break;
            }

            failedAttempts++;
            TimeSpan delay = ConnectRetryDelay.For(failedAttempts, unauthorized);

            _logger.LogInformation("Retrying SignalR connection in {DelaySeconds} seconds (attempt {Attempt})", delay.TotalSeconds, failedAttempts);
            await Task.Delay(delay);
        }
    }

    public event Action<bool>? ConnectionStateChanged;

    public event Action? MusicStatusSent;

    // The server turned the connection away. If it says this kiosk's credential is dead (revoked
    // by an Admin, or replaced), forget it and restart: startup then shows a pairing code. Anything
    // less certain just retries slowly, so a server hiccup never costs a kiosk its credential.
    private async Task HandleRejectedAsync(string clientId)
    {
        await RestartIfCredentialRevokedAsync();

        _logger.LogError(KioskCredentials.Current is null
            ? "SignalR connection refused: the server didn't accept this kiosk's shared secret. Restart the kiosk to pair it."
            : "SignalR connection refused, but the server didn't say the credential is invalid. Retrying.");
    }

    private const int RestartRequestedExitCode = 75;

    // How long a dropped connection is given to come back before the kiosk asks whether it was
    // dropped because its credential was revoked. A revoke closes the connection, and the
    // automatic reconnect then just keeps getting 401s.
    private static readonly TimeSpan RevocationCheckDelay = TimeSpan.FromSeconds(3);

    private async Task RestartIfCredentialRevokedAsync()
    {
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID"), out Guid clientId)
            || !await KioskEnrolmentStartup.IsCredentialRejectedAsync(clientId))
        {
            return;
        }

        _logger.LogError("The server no longer accepts this kiosk's credential (revoked or replaced). Restarting to pair it again.");

        KioskCredentials.Forget();

        // The Watchdog relaunches the client straight away on this exit code.
        KioskLog.Closing(KioskLastExit.Requested);
        Environment.Exit(RestartRequestedExitCode);
    }

    private async Task CheckForRevocationIfStillDisconnectedAsync()
    {
        try
        {
            await Task.Delay(RevocationCheckDelay);

            if (!_isConnected)
            {
                await RestartIfCredentialRevokedAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Couldn't check whether this kiosk's credential was revoked: {Message}", ex.Message);
        }
    }

    private void SetConnected(bool connected)
    {
        if (_isConnected == connected)
        {
            return;
        }

        _isConnected = connected;

        if (!connected)
        {
            _status.Disconnected();
        }

        try
        {
            ConnectionStateChanged?.Invoke(connected);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A ConnectionStateChanged handler threw");
        }
    }

    private HubConnection BuildConnection(string url, bool allowInsecureSsl, List<Action<HubConnection>> registrations)
    {
        HubConnection connection = new HubConnectionBuilder()
            .WithUrl(url, options =>
            {
                // Asked again on every connect and reconnect, so a rotated credential is picked up.
                options.AccessTokenProvider = () => Task.FromResult(KioskCredentials.Current);

                if (allowInsecureSsl && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    options.HttpMessageHandlerFactory = handler =>
                    {
                        if (handler is HttpClientHandler httpClientHandler)
                        {
                            httpClientHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                        }

                        return handler;
                    };

                    options.WebSocketConfiguration = webSocketOptions =>
                    {
                        webSocketOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                    };
                }
            })
            .WithAutomaticReconnect(new RetryForeverPolicy())
            .Build();

        connection.Closed += error => HandleClosedAsync(error, url, allowInsecureSsl, registrations);

        connection.Reconnecting += (error) =>
        {
            SetConnected(false);
            _logger.LogWarning("SignalR connection lost. Attempting to reconnect...");

            _ = Task.Run(CheckForRevocationIfStillDisconnectedAsync);

            return Task.CompletedTask;
        };

        connection.Reconnected += async (connectionId) =>
        {
            _logger.LogInformation("SignalR connection reestablished. Connection ID: {ConnectionId}", connectionId);

            SetConnected(true);

            await SendStatus();
        };

        foreach (Action<HubConnection> register in registrations)
        {
            register(connection);
        }

        KioskMediaTokens.Issuer = () => connection.InvokeAsync<KioskMediaTokenDTO?>(ClientHubMethods.IssueMediaToken);

        return connection;
    }

    /// <summary>
    /// WithAutomaticReconnect's RetryForeverPolicy never gives up on its own, so Closed only fires
    /// for faults automatic reconnect can't recover from itself (e.g. a transport-level break during
    /// the handshake, like an HTTP/2 CANCEL stream reset). Rebuilds the connection from scratch and
    /// retries indefinitely instead of giving up after a handful of attempts, which previously left
    /// the client permanently disconnected despite logging that it would "keep trying in the background".
    /// </summary>
    private async Task HandleClosedAsync(Exception? error, string url, bool allowInsecureSsl, List<Action<HubConnection>> registrations)
    {
        SetConnected(false);
        _logger.LogWarning(error, "SignalR connection closed unexpectedly outside automatic reconnect. Rebuilding connection.");

        while (_isConnected == false)
        {
            try
            {
                HubConnection? previous = _connection;

                _connection = BuildConnection(url, allowInsecureSsl, registrations);

                if (previous != null)
                {
                    await previous.DisposeAsync();
                }

                await _connection.StartAsync();

                SetConnected(true);

                _logger.LogInformation("Reconnected to SignalR server successfully after an unexpected close.");

                await SendStatus();
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Reconnect after close was refused ({StatusCode}); checking whether this kiosk was revoked.", ex.StatusCode);

                await RestartIfCredentialRevokedAsync();
                await Task.Delay(5000);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Reconnect-after-close attempt failed, retrying in 5 seconds.");

                await Task.Delay(5000);
            }
        }
    }

    private static bool ShouldAllowInsecureSsl()
    {
        string? allowInsecureSsl = Environment.GetEnvironmentVariable("LANYARD_CLIENT_ALLOW_INSECURE_SSL");

        return bool.TryParse(allowInsecureSsl, out bool allow) && allow;
    }

    private async Task SendStatus()
    {
        _logger.LogInformation("Sending status to server...");

        await _status.SendAsync();
    }

    private async Task SendZoneScoreboardStatusToServer()
    {
        try
        {
            _logger.LogInformation("Sending zone scoreboard status to server...");

            string? clientIdValue = Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID");
            if (!Guid.TryParse(clientIdValue, out Guid clientId))
            {
                _logger.LogWarning("Cannot send laser game status: LANYARD_CLIENT_ID is missing or invalid.");
                return;
            }

            LaserGameStatusDTO status = _gameStateService.GetCurrentStatus();
            status.ClientId = clientId;

            await SendLaserGameStatusAsync(status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending zone scoreboard status to server: {Message}", ex.Message);
        }
    }

    private async Task SendAvailableNetworkInterfacesToServer()
    {
        try
        {
            _logger.LogInformation("Sending available network interfaces to server...");

            // A list, so the cards are read here and not while the connection is sending.
            List<NetworkInterfaceDto> interfaces = [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
                .Select(x => new NetworkInterfaceDto
                {
                    PhysicalAddress = x.GetPhysicalAddress().ToString(),
                    Name = x.Name,
                })
                .DistinctBy(x => x.PhysicalAddress)
                .Where(x => x.PhysicalAddress != PhysicalAddress.None.ToString())];

            await _connection!.InvokeAsync("UpdateAvailableNetworkInterfaces", interfaces);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending available network interfaces to server: {Message}", ex.Message);
        }
    }

    private async Task SendAvailableDmxDevicesToServer()
    {
        try
        {
            _logger.LogInformation("Sending available DMX devices to server...");

            List<string> devices = await _dmxController.GetAvailableDevicesAsync();

            await _connection!.InvokeAsync("UpdateAvailableDmxDevices", devices);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending available DMX devices to server: {Message}", ex.Message);
        }
    }

    // Throws if any of it wasn't acknowledged, because the server can't pick the next song without it.
    private async Task SendMusicPlayerStatusToServer()
    {
        _logger.LogInformation("Sending music player status to server...");

        HubConnection connection = _connection!;

        // Read again before each one, so a song that changes meanwhile isn't put back.
        await connection.InvokeAsync("PlaybackStateChanged", _musicPlayer.GetStatus().State);

        if (_musicPlayer.GetStatus().Queue is { Count: > 0 } queue)
        {
            await connection.InvokeAsync("QueueChanged", queue);
        }

        await connection.InvokeAsync("PlayerVolumeChanged", _musicPlayer.GetStatus().Volume);
        await connection.InvokeAsync("CurrentPlayingSongChanged", _musicPlayer.GetStatus().SongId);
        await connection.InvokeAsync("PlaylistChanged", _musicPlayer.GetStatus().PlaylistId);
    }

    private async Task SendAvailableScreensToServer()
    {
        try
        {
            _logger.LogInformation("Sending available screens to server...");

            Guid clientId = Guid.Parse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID")!);

            // One read of the screen list, so every index comes from the same order.
            List<ClientAvailableScreenDTO> screens = DisplaySnapshot.Take()
                .Select(x => new ClientAvailableScreenDTO()
                {
                    ClientId = clientId,
                    Name = x.Screen.DeviceName,
                    Width = x.Screen.Bounds.Width,
                    Height = x.Screen.Bounds.Height,
                    Index = x.Index
                })
                .ToList();

            await _connection!.InvokeAsync("UpdateAvailableScreens", screens);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending available screens to server: {Message}", ex.Message);
        }
    }

    private void WatchDisplayChanges()
    {
        // Connect runs again after a close; subscribe once for the life of the process.
        if (Interlocked.Exchange(ref _watchingDisplayChanges, 1) == 1)
        {
            return;
        }

        SystemEvents.DisplaySettingsChanged += (_, _) => _ = OnDisplaySettingsChangedAsync();
    }

    private async Task OnDisplaySettingsChangedAsync()
    {
        // Windows raises several of these for one plug or resolution change; send once it settles.
        CancellationTokenSource debounce = new();
        Interlocked.Exchange(ref _displayChangeDebounce, debounce)?.Cancel();

        try
        {
            await Task.Delay(DisplayChangeDebounce, debounce.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!IsConnected)
        {
            return;
        }

        _logger.LogInformation("The display settings changed; re-sending the screen list.");

        await SendAvailableScreensToServer();
    }

    private async Task SendAvailableAudioDevicesToServer()
    {
        try
        {
            _logger.LogInformation("Sending available audio devices to server...");

            using MMDeviceEnumerator enumerator = new();

            List<ClientAvailableAudioDeviceDTO> devices = [];

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    devices.Add(new ClientAvailableAudioDeviceDTO()
                    {
                        ClientId = Guid.Parse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID")!),
                        Name = device.FriendlyName,
                        Id = device.ID,
                    });
                }
            }

            await _connection!.InvokeAsync("UpdateAvailableAudioDevices", devices);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending available audio devices to server: {Message}", ex.Message);
        }
    }

    private async Task SendAvailableVideoDevicesToServer()
    {
        try
        {
            _logger.LogInformation("Sending available video devices to server...");

            // Listed first, so a list that comes back late goes out on the connection there is by then.
            List<ClientAvailableVideoDeviceDTO> devices = await _videoDevices.RunAsync();

            await _connection!.InvokeAsync("UpdateAvailableVideoDevices", devices);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending available video devices to server: {Message}", ex.Message);
        }
    }

    /// <summary>Tells the server which cameras are plugged in now. Also done before a self-test of them.</summary>
    public static async Task SendVideoDevicesAsync(HubConnection connection)
    {
        await connection.InvokeAsync("UpdateAvailableVideoDevices", await _videoDevices.RunAsync());
    }

    // A camera that doesn't answer holds on to one thread, however often the cameras are listed.
    private static readonly OneAtATime<List<ClientAvailableVideoDeviceDTO>> _videoDevices = new(GetVideoDevices);

    // A list rather than a query, which would ask each camera its name while the connection is
    // sending. A camera that didn't answer would then hold up everything else the kiosk sends.
    private static List<ClientAvailableVideoDeviceDTO> GetVideoDevices() =>
        [.. DsDevice.GetDevicesOfCat(FilterCategory.VideoInputDevice)
            .Select(x => new ClientAvailableVideoDeviceDTO()
            {
                ClientId = Guid.Parse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID")!),
                DeviceName = x.Name,
                DeviceId = x.ClassID,
            })];

    public async Task SendLaserGameStatusAsync(LaserGameStatusDTO status)
    {
        await _connection!.InvokeAsync(ClientHubMethods.UpdateLaserGameStatus, status);
    }

    public bool IsConnected => _connection?.State == HubConnectionState.Connected;

    public async Task<bool> ReportKioskHealthAsync(KioskHealthReportDTO report)
    {
        if (_connection is null || _connection.State != HubConnectionState.Connected)
        {
            return false;
        }

        return await _connection.InvokeAsync<bool>("ReportKioskHealth", report);
    }

    public async Task ReportPacketCaptureStateAsync(PacketCaptureStateDTO state)
    {
        if (_connection is null || _connection.State != HubConnectionState.Connected)
        {
            return;
        }

        // Fire-and-forget: a report that never arrives is replaced by the next one.
        await _connection.SendAsync(ClientHubMethods.ReportPacketCaptureState, state);
    }

    public async Task SendKioskHistoryAsync(KioskHistoryReplyDTO reply)
    {
        if (_connection is null || _connection.State != HubConnectionState.Connected)
        {
            return;
        }

        await _connection.SendAsync(ClientHubMethods.SendKioskHistory, reply);
    }

    public async Task<string> IssueKioskTokenAsync()
    {
        // The page keeps the token it opened with, so opening it without one leaves it without
        // one until the kiosk next restarts.
        await ConnectingWait.WhileAsync(() => _connection?.State is HubConnectionState.Connecting or HubConnectionState.Reconnecting, ConnectingWait.Max);

        if (_connection is null || _connection.State != HubConnectionState.Connected)
        {
            return string.Empty;
        }

        return await _connection.InvokeAsync<string>("IssueKioskToken");
    }
}

public class RetryForeverPolicy : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext) => TimeSpan.FromSeconds(5);
}
