using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Lanyard.Client.Controllers;
using Lanyard.Client.PacketSniffing;
using Lanyard.Client.Security;
using Lanyard.Client.SignalR;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.Pipeline;
using Microsoft.Extensions.Logging;

namespace Lanyard.Client.GameRecordings;

public interface IPacketCaptureCoordinator
{
    PacketCaptureStateDTO GetState();

    Task<PacketCaptureCommandResultDTO> StartRecordingAsync(StartPacketRecordingRequestDTO request);
    Task<PacketCaptureCommandResultDTO> StopRecordingAsync();

    /// <summary>
    /// Accepts straight away (or refuses), then downloads the recording from File Manager with the
    /// kiosk's credential and replays it in the background, reporting progress as state.
    /// </summary>
    Task<PacketCaptureCommandResultDTO> StartReplayAsync(StartPacketReplayRequestDTO request);

    /// <summary>Replays a file on this machine, for the LANYARD_CLIENT_REPLAY_FILE developer flag.</summary>
    Task<PacketCaptureCommandResultDTO> StartReplayFromFileAsync(string path, double speed, CancellationToken cancellationToken);

    Task<PacketCaptureCommandResultDTO> StopReplayAsync();

    /// <summary>Starts listening for games and connections, and uploads anything left from before.</summary>
    void Start();
}

/// <summary>
/// The kiosk end of recording and replaying laser games. It does one thing at a time: recording
/// and replaying are never on together, so a replayed game is never recorded as a real one.
/// Finished recordings wait in <see cref="CaptureDirectory"/> until the server takes them, and
/// are retried on every reconnect for up to <see cref="KeepUnsentFor"/>.
/// </summary>
/// <remarks>
/// Hub handlers here must return quickly: the SignalR client handles the server's messages one at
/// a time, so a handler that waits on a download holds up DMX, music and everything else. Slow
/// work (downloading, playing) runs in the background and is reported through state.
/// </remarks>
public sealed class PacketCaptureCoordinator(
    IPacketSniffer sniffer,
    ILaserPacketPipeline pipeline,
    IGameStateService gameState,
    ISignalRClient signalRClient,
    ILogger<PacketCaptureCoordinator> logger) : IPacketCaptureCoordinator
{
    public static readonly TimeSpan KeepUnsentFor = TimeSpan.FromDays(7);

    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromMinutes(2);

    public static string CaptureDirectory { get; } = Path.Combine(ClientIdentity.DataDirectory, "packet-captures");
    private static string ReplayCacheDirectory { get; } = Path.Combine(CaptureDirectory, "replay-cache");

    // Commands arrive from the hub and the startup flag; one at a time keeps the mode honest. Held
    // only while deciding and switching, never across a download or a whole replay.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    private readonly object _stateLock = new();

    private PacketCaptureMode _mode = PacketCaptureMode.Idle;
    private DateTime? _startedUtc;
    private string? _name;
    private double _speed;
    private long _replayPlayed;
    private int _replayTotal;
    private string? _lastMessage;
    private bool _lastMessageIsError;
    private int _pendingUploads;
    private DateTime _lastProgressReport = DateTime.MinValue;

    private LaserCaptureRecorder? _recorder;
    private string? _recordingPath;

    // Cancels a download or a replay. Never disposed: Stop may still hold it after the replay
    // ends by itself, and a token source with no timer has nothing worth freeing.
    private CancellationTokenSource? _replayCancel;
    private Task? _replayTask;

    private int _started;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        // Only live games count towards a recording; a replay never runs while one is going.
        gameState.GameStarted += () =>
        {
            if (gameState.Source == LaserPacketSource.Live)
            {
                Volatile.Read(ref _recorder)?.OnGameStarted();
            }
        };

        gameState.GameEnded += () =>
        {
            if (gameState.Source == LaserPacketSource.Live)
            {
                Volatile.Read(ref _recorder)?.OnGameEnded();
            }
        };

        pipeline.LiveGameTookOver += OnLiveGameTookOverWhileIdle;

        signalRClient.ConnectionStateChanged += connected =>
        {
            if (connected)
            {
                _ = Task.Run(async () =>
                {
                    await UploadPendingAsync();
                    await ReportStateAsync(force: true);
                });
            }
        };

        _ = Task.Run(UploadPendingAsync);
    }

    public PacketCaptureStateDTO GetState()
    {
        lock (_stateLock)
        {
            LaserCaptureRecorder? recorder = _recorder;
            long played = Interlocked.Read(ref _replayPlayed);
            bool recording = _mode == PacketCaptureMode.Recording;

            return new PacketCaptureStateDTO
            {
                Mode = _mode,
                StartedUtc = _startedUtc,
                Packets = recording ? recorder?.Recorded ?? 0 : played,
                Dropped = recording ? recorder?.Dropped ?? 0 : 0,
                ProgressPercent = recording || _replayTotal == 0 ? 0 : (int)(played * 100 / _replayTotal),
                Speed = _speed,
                Name = _name,
                PendingUploads = _pendingUploads,
                LastMessage = _lastMessage,
                LastMessageIsError = _lastMessageIsError,
                UpdatedUtc = DateTime.UtcNow,
            };
        }
    }

    public async Task<PacketCaptureCommandResultDTO> StartRecordingAsync(StartPacketRecordingRequestDTO request)
    {
        await _gate.WaitAsync();

        try
        {
            switch (CurrentMode())
            {
                case PacketCaptureMode.Recording:
                    return Refuse("This kiosk is already recording.");
                case PacketCaptureMode.Downloading:
                case PacketCaptureMode.Replaying:
                    return Refuse("A replay is running on this kiosk. Stop it before recording.");
            }

            if (!sniffer.IsCapturing)
            {
                return Refuse("This kiosk isn't capturing game packets, so there's nothing to record. Check its zone scoreboard settings and that Npcap is installed.");
            }

            if (CurrentMode() == PacketCaptureMode.ReplayFinished)
            {
                // The replay's final scores are still up; recording follows the arena again.
                pipeline.SwitchSource(LaserPacketSource.Live);
                ClearReplay(message: null, isError: false);
            }

            Directory.CreateDirectory(CaptureDirectory);

            string path = Path.Combine(CaptureDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24] + LaserCaptureFormat.FileExtension);
            string? note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();

            if (note is { Length: > StartPacketRecordingRequestDTO.MaxNoteLength })
            {
                note = note[..StartPacketRecordingRequestDTO.MaxNoteLength];
            }

            // Claimed before the file exists, so an upload pass running now never picks it up.
            lock (_stateLock)
            {
                _recordingPath = path;
            }

            LaserCaptureRecorder recorder;
            FileStream? file = null;

            try
            {
                file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 4096, useAsync: true);

                recorder = new LaserCaptureRecorder(file, BuildHeader(note, request.Mode), new LaserCaptureRecordingOptions
                {
                    Mode = request.Mode,
                    MaxDuration = TimeSpan.FromMinutes(PacketCaptureRules.ClampMaxMinutes(request.MaxMinutes)),
                });

                recorder.Start();
            }
            catch
            {
                if (file != null)
                {
                    await file.DisposeAsync();
                }

                TryDelete(path);

                lock (_stateLock)
                {
                    _recordingPath = null;
                }

                throw;
            }

            sniffer.AttachRecorder(recorder);

            lock (_stateLock)
            {
                _recorder = recorder;
                _mode = PacketCaptureMode.Recording;
                _startedUtc = recorder.StartedUtc;
                _name = note;
                _speed = 0;
                SetMessage(null, false);
            }

            logger.LogInformation("Recording laser game packets to {Path} ({Mode}, up to {Minutes} min).", path, request.Mode, PacketCaptureRules.ClampMaxMinutes(request.MaxMinutes));

            _ = recorder.Completion.ContinueWith(task => OnRecordingFinishedAsync(recorder, path, task.Result), TaskScheduler.Default).Unwrap();

            await ReportStateAsync(force: true);

            return PacketCaptureCommandResultDTO.Ok(GetState());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't start recording laser game packets.");

            return Refuse($"Couldn't start recording: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PacketCaptureCommandResultDTO> StopRecordingAsync()
    {
        LaserCaptureRecorder? recorder;

        lock (_stateLock)
        {
            recorder = _mode == PacketCaptureMode.Recording ? _recorder : null;
        }

        if (recorder == null)
        {
            return Refuse("This kiosk isn't recording.");
        }

        // Writing the footer takes milliseconds; the state settles in OnRecordingFinishedAsync.
        await recorder.StopAsync();

        for (int i = 0; i < 50 && CurrentMode() == PacketCaptureMode.Recording; i++)
        {
            await Task.Delay(20);
        }

        return PacketCaptureCommandResultDTO.Ok(GetState());
    }

    private async Task OnRecordingFinishedAsync(LaserCaptureRecorder recorder, string path, LaserCaptureRecordingResult result)
    {
        // Detach first, so no packet reaches a recorder that has finished.
        sniffer.AttachRecorder(null);

        lock (_stateLock)
        {
            if (ReferenceEquals(_recorder, recorder))
            {
                _recorder = null;
            }
        }

        await recorder.DisposeAsync();

        string message;
        bool isError = false;

        if (result.Reason == LaserCaptureStopReason.Failed)
        {
            message = $"Recording stopped because the file couldn't be written: {result.Error}";
            isError = true;
        }
        else if (result.Packets == 0)
        {
            message = "Nothing was recorded: no game packets arrived.";
            TryDelete(path);
        }
        else
        {
            string why = result.Reason switch
            {
                LaserCaptureStopReason.GameFinished => "the game finished",
                LaserCaptureStopReason.MaxDuration => "it reached its time limit",
                LaserCaptureStopReason.MaxSize => "it reached its size limit",
                _ => "it was stopped",
            };

            message = $"Recorded {result.Packets:N0} packets ({result.Games} whole {(result.Games == 1 ? "game" : "games")}); stopped because {why}.";

            if (result.Dropped > 0)
            {
                message += $" {result.Dropped:N0} packets were missed.";
            }
        }

        logger.LogInformation("Laser game recording {Path} finished ({Reason}): {Packets} packets, {Dropped} dropped, {Games} games.", path, result.Reason, result.Packets, result.Dropped, result.Games);

        lock (_stateLock)
        {
            if (_mode == PacketCaptureMode.Recording && _recorder == null)
            {
                _mode = PacketCaptureMode.Idle;
                _startedUtc = null;
                _name = null;
            }

            if (string.Equals(_recordingPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _recordingPath = null;
            }

            SetMessage(message, isError);
        }

        await ReportStateAsync(force: true);
        await UploadPendingAsync();
    }

    public async Task<PacketCaptureCommandResultDTO> StartReplayAsync(StartPacketReplayRequestDTO request)
    {
        if (!PacketCaptureRules.IsAllowedSpeed(request.Speed))
        {
            return Refuse($"{request.Speed}x isn't a replay speed this kiosk supports.");
        }

        if (request.FileId == Guid.Empty || request.RecordingId == Guid.Empty)
        {
            return Refuse("No recording was chosen.");
        }

        CancellationTokenSource cancel;

        await _gate.WaitAsync();

        try
        {
            if (RefuseIfBusy() is PacketCaptureCommandResultDTO busy)
            {
                return busy;
            }

            // Checked now so staff hear at once; checked again under the pipeline's lock when the
            // replay actually starts, in case a game begins during the download.
            if (gameState.Source == LaserPacketSource.Live && gameState.GetGameStatus() != GameStatus.NotStarted)
            {
                return Refuse(GameInProgress);
            }

            cancel = new CancellationTokenSource();

            lock (_stateLock)
            {
                _mode = PacketCaptureMode.Downloading;
                _startedUtc = DateTime.UtcNow;
                _name = request.Name;
                _speed = request.Speed;
                _replayCancel = cancel;
                SetMessage(null, false);
            }
        }
        finally
        {
            _gate.Release();
        }

        _ = Task.Run(() => DownloadAndReplayAsync(request, cancel));

        await ReportStateAsync(force: true);

        return PacketCaptureCommandResultDTO.Ok(GetState());
    }

    private async Task DownloadAndReplayAsync(StartPacketReplayRequestDTO request, CancellationTokenSource cancel)
    {
        LaserCapture capture;

        try
        {
            DeleteExpiredFiles();

            string path = await DownloadAsync(request.RecordingId, request.FileId, cancel.Token);

            try
            {
                await using FileStream file = File.OpenRead(path);
                capture = await LaserCaptureReader.ReadAsync(file, cancel.Token);
            }
            catch (LaserCaptureFormatException)
            {
                // Don't keep a bad copy: the next try downloads it again.
                TryDelete(path);
                throw;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Stop pressed during the download; StopReplayAsync has already settled the state.
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't fetch recording {RecordingId} (file {FileId}) to replay.", request.RecordingId, request.FileId);

            if (ReplayStillWanted(cancel))
            {
                ClearReplay(ex is LaserCaptureFormatException ? $"That recording can't be read: {ex.Message}" : $"Couldn't download the recording: {ex.Message}", isError: true);
                await ReportStateAsync(force: true);
            }

            return;
        }

        await _gate.WaitAsync();

        try
        {
            if (!ReplayStillWanted(cancel))
            {
                return;
            }

            string? refusal = BeginReplay(capture, request.Speed, request.Name, cancel);

            if (refusal != null)
            {
                ClearReplay(refusal, isError: true);
            }
        }
        finally
        {
            _gate.Release();
        }

        await ReportStateAsync(force: true);
    }

    public async Task<PacketCaptureCommandResultDTO> StartReplayFromFileAsync(string path, double speed, CancellationToken cancellationToken)
    {
        LaserCapture capture;

        try
        {
            await using FileStream file = File.OpenRead(path);
            capture = await LaserCaptureReader.ReadAsync(file, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LaserCaptureFormatException)
        {
            return Refuse($"Couldn't read {path}: {ex.Message}");
        }

        await _gate.WaitAsync(cancellationToken);

        try
        {
            if (RefuseIfBusy() is PacketCaptureCommandResultDTO busy)
            {
                return busy;
            }

            string? refusal = BeginReplay(capture, speed, capture.Header.Note ?? Path.GetFileName(path), new CancellationTokenSource());

            if (refusal != null)
            {
                return Refuse(refusal);
            }
        }
        finally
        {
            _gate.Release();
        }

        await ReportStateAsync(force: true);

        return PacketCaptureCommandResultDTO.Ok(GetState());
    }

    private const string GameInProgress = "A real game is in progress on this arena. Try again once it has ended.";

    /// <summary>Starts playing in the background. Caller holds <see cref="_gate"/>. Returns why it couldn't, or null.</summary>
    private string? BeginReplay(LaserCapture capture, double speed, string? name, CancellationTokenSource cancel)
    {
        LaserReplayRunner runner = new(pipeline);

        if (!runner.TryBegin())
        {
            return GameInProgress;
        }

        lock (_stateLock)
        {
            _mode = PacketCaptureMode.Replaying;
            _startedUtc = DateTime.UtcNow;
            _name = name;
            _speed = speed;
            _replayTotal = capture.Packets.Count;
            Interlocked.Exchange(ref _replayPlayed, 0);
            _replayCancel = cancel;
            SetMessage(null, false);
        }

        logger.LogInformation("Replaying {Name}: {Packets} packets at {Speed}x.", name, capture.Packets.Count, speed);

        // Reported on the replay's own thread, in order: a Progress<T> would post each one to the
        // thread pool, where they can land out of order or after the replay has been cleared.
        InlineProgress progress = new(p =>
        {
            Interlocked.Exchange(ref _replayPlayed, p.PacketsPlayed);
            _ = ReportStateAsync(force: false);
        });

        _replayTask = Task.Run(async () =>
        {
            LaserReplayOutcome outcome;

            try
            {
                outcome = await runner.PlayAsync(capture, speed, progress, cancel.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The replay of {Name} failed.", name);

                if (ReplayStillWanted(cancel))
                {
                    pipeline.SwitchSource(LaserPacketSource.Live);
                    ClearReplay($"The replay failed: {ex.Message}", isError: true);
                    await ReportStateAsync(force: true);
                }

                return;
            }

            logger.LogInformation("Replay of {Name} ended ({End}) after {Played} of {Total} packets.", name, outcome.End, outcome.PacketsPlayed, outcome.TotalPackets);

            switch (outcome.End)
            {
                case LaserReplayEnd.Completed:
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_replayCancel, cancel))
                        {
                            _mode = PacketCaptureMode.ReplayFinished;
                            Interlocked.Exchange(ref _replayPlayed, outcome.PacketsPlayed);
                            SetMessage("Replay finished. Its final scores stay up until the next game starts or you stop the replay.", false);
                        }
                    }

                    break;
                case LaserReplayEnd.TakenOver:
                    if (ReplayStillWanted(cancel))
                    {
                        ClearReplay("A real game started on the arena, so the replay stopped.", isError: false);
                    }

                    break;
                default:
                    // Stopped: StopReplayAsync settles the state itself.
                    break;
            }

            await ReportStateAsync(force: true);
        });

        return null;
    }

    public async Task<PacketCaptureCommandResultDTO> StopReplayAsync()
    {
        await _gate.WaitAsync();

        try
        {
            CancellationTokenSource? cancel;
            Task? running;
            PacketCaptureMode mode;

            lock (_stateLock)
            {
                mode = _mode;
                cancel = _replayCancel;
                running = mode == PacketCaptureMode.Replaying ? _replayTask : null;
            }

            if (mode is not (PacketCaptureMode.Downloading or PacketCaptureMode.Replaying or PacketCaptureMode.ReplayFinished))
            {
                return Refuse("No replay is running on this kiosk.");
            }

            cancel?.Cancel();

            if (running != null)
            {
                await running;
            }

            // Back to the arena: the replay's game and scores leave the screen. A no-op if a live
            // game has already taken over.
            pipeline.SwitchSource(LaserPacketSource.Live);
            ClearReplay("Replay stopped.", isError: false);

            await ReportStateAsync(force: true);

            return PacketCaptureCommandResultDTO.Ok(GetState());
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnLiveGameTookOverWhileIdle()
    {
        // While playing, the replay runner sees the takeover itself. Afterwards only the final
        // scores were on screen, and the live game has just replaced them.
        if (CurrentMode() == PacketCaptureMode.ReplayFinished)
        {
            ClearReplay("A real game started, so the replay's scores were cleared.", isError: false);
            _ = ReportStateAsync(force: true);
        }
    }

    /// <summary>True while this replay is still the current one, i.e. nobody stopped or replaced it.</summary>
    private bool ReplayStillWanted(CancellationTokenSource cancel)
    {
        lock (_stateLock)
        {
            return ReferenceEquals(_replayCancel, cancel) && !cancel.IsCancellationRequested;
        }
    }

    private void ClearReplay(string? message, bool isError)
    {
        lock (_stateLock)
        {
            _mode = PacketCaptureMode.Idle;
            _startedUtc = null;
            _name = null;
            _speed = 0;
            _replayTotal = 0;
            Interlocked.Exchange(ref _replayPlayed, 0);
            _replayCancel = null;
            _replayTask = null;

            if (message != null)
            {
                SetMessage(message, isError);
            }
        }
    }

    private PacketCaptureCommandResultDTO? RefuseIfBusy() => CurrentMode() switch
    {
        PacketCaptureMode.Recording => Refuse("This kiosk is recording. Stop the recording before replaying."),
        PacketCaptureMode.Downloading or PacketCaptureMode.Replaying => Refuse("A replay is already running on this kiosk."),
        _ => null,
    };

    private PacketCaptureCommandResultDTO Refuse(string error) => PacketCaptureCommandResultDTO.Refused(error, GetState());

    private PacketCaptureMode CurrentMode()
    {
        lock (_stateLock)
        {
            return _mode;
        }
    }

    // Caller holds _stateLock.
    private void SetMessage(string? message, bool isError)
    {
        _lastMessage = message;
        _lastMessageIsError = isError;
    }

    private LaserCaptureHeader BuildHeader(string? note, LaserCaptureStopMode mode)
    {
        Lanyard.Infrastructure.DTO.ZoneScoreboard.ZoneScoreboardSettingsDTO? settings = sniffer.CurrentSettings;

        return new LaserCaptureHeader
        {
            RecordedAtUtc = DateTime.UtcNow,
            ClientVersion = ClientDiagnosticsController.GetClientVersion(),
            Note = note,
            Mode = mode.ToString(),
            Settings = settings == null ? null : new LaserCaptureSettings
            {
                SourceIp = settings.SourceIp,
                DestinationIp = settings.DestinationIp,
                UseCaptureFilter = settings.UseCaptureFilter,
                PromiscuousCapture = settings.PromiscuousCapture,
                CaptureFilterApplied = sniffer.CaptureFilter,
                ZoneScoreboardVersion = settings.ZoneScoreboardVersion.ToString(),
            },
        };
    }

    private async Task ReportStateAsync(bool force)
    {
        if (!force)
        {
            DateTime now = DateTime.UtcNow;

            lock (_stateLock)
            {
                if (now - _lastProgressReport < ProgressReportInterval)
                {
                    return;
                }

                _lastProgressReport = now;
            }
        }

        try
        {
            await signalRClient.ReportPacketCaptureStateAsync(GetState());
        }
        catch (Exception ex)
        {
            // The next change reports again; a dropped report only delays the Clients page.
            logger.LogDebug(ex, "Couldn't report the packet capture state to the server.");
        }
    }

    private async Task<string> DownloadAsync(Guid recordingId, Guid fileId, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ReplayCacheDirectory);

        // The name comes from the server's ids, never from a path it sends.
        string path = Path.Combine(ReplayCacheDirectory, recordingId.ToString("N") + LaserCaptureFormat.FileExtension);

        if (File.Exists(path))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }

        using HttpClient http = CreateHttpClient();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HttpTimeout);

        using HttpRequestMessage request = new(HttpMethod.Get, $"api/files/download/{fileId}");
        KioskCredentials.ApplyTo(request);

        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength > LaserCaptureReader.MaxFileBytes)
        {
            throw new LaserCaptureFormatException("The file is too big to be a laser game recording.");
        }

        string partial = path + ".part";

        await using (FileStream file = new(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await response.Content.CopyToAsync(file, timeout.Token);
        }

        File.Move(partial, path, overwrite: true);

        return path;
    }

    private enum UploadOutcome
    {
        /// <summary>Uploaded, or rejected for good; either way it's gone.</summary>
        Done,

        /// <summary>This file can't be opened right now; try the others.</summary>
        Skipped,

        /// <summary>The server didn't take it; stop until the next reconnect.</summary>
        TryLater,
    }

    private async Task UploadPendingAsync()
    {
        if (!await _uploadGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            DeleteExpiredFiles();

            if (!Directory.Exists(CaptureDirectory) || !Guid.TryParse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ID"), out Guid clientId))
            {
                return;
            }

            string? recording;

            lock (_stateLock)
            {
                recording = _recordingPath;
            }

            List<string> pending = Directory.GetFiles(CaptureDirectory, "*" + LaserCaptureFormat.FileExtension)
                .Where(path => !string.Equals(path, recording, StringComparison.OrdinalIgnoreCase))
                .Order()
                .ToList();

            SetPending(pending.Count);

            if (pending.Count == 0 || !signalRClient.IsConnected)
            {
                return;
            }

            using HttpClient http = CreateHttpClient();
            int left = pending.Count;

            foreach (string path in pending)
            {
                UploadOutcome outcome = await TryUploadAsync(http, clientId, path);

                if (outcome == UploadOutcome.TryLater)
                {
                    break;
                }

                if (outcome == UploadOutcome.Done)
                {
                    SetPending(--left);
                }
            }

            await ReportStateAsync(force: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Uploading finished laser game recordings failed; trying again on the next reconnect.");
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    private async Task<UploadOutcome> TryUploadAsync(HttpClient http, Guid clientId, string path)
    {
        FileStream file;

        try
        {
            file = File.OpenRead(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("Couldn't open recording {Path} to upload yet: {Error}", path, ex.Message);
            return UploadOutcome.Skipped;
        }

        bool delete = false;

        try
        {
            using CancellationTokenSource timeout = new(HttpTimeout);
            using MultipartFormDataContent form = new();
            using StreamContent content = new(file);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
            form.Add(content, PacketCaptureRoutes.FileField, Path.GetFileName(path));

            using HttpRequestMessage request = new(HttpMethod.Post, PacketCaptureRoutes.Upload(clientId)) { Content = form };
            KioskCredentials.ApplyTo(request);

            HttpResponseMessage response;

            try
            {
                response = await http.SendAsync(request, timeout.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                logger.LogInformation("Couldn't upload recording {Path} yet: {Error}", path, ex.Message);
                return UploadOutcome.TryLater;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    delete = true;
                    logger.LogInformation("Uploaded laser game recording {Path} to the server.", path);
                    SetMessageAndKeepMode("Recording uploaded to File Manager.", false);
                    return UploadOutcome.Done;
                }

                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
                {
                    // The server will never take this file; keeping it would block every later one.
                    delete = true;
                    logger.LogWarning("The server rejected recording {Path} ({Status}): {Reason}", path, (int)response.StatusCode, await response.Content.ReadAsStringAsync());
                    SetMessageAndKeepMode($"The server couldn't take a recording ({(int)response.StatusCode}), so it was discarded.", true);
                    return UploadOutcome.Done;
                }

                // 401/403/404/5xx: a server without the endpoint yet, or one that's struggling. Keep it.
                logger.LogInformation("The server didn't take recording {Path} yet ({Status}); keeping it for later.", path, (int)response.StatusCode);
                return UploadOutcome.TryLater;
            }
        }
        finally
        {
            await file.DisposeAsync();

            if (delete)
            {
                TryDelete(path);
            }
        }
    }

    private void DeleteExpiredFiles()
    {
        try
        {
            if (!Directory.Exists(CaptureDirectory))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - KeepUnsentFor;

            string? recording;

            lock (_stateLock)
            {
                recording = _recordingPath;
            }

            foreach (string path in Directory.EnumerateFiles(CaptureDirectory, "*", SearchOption.AllDirectories))
            {
                if (!string.Equals(path, recording, StringComparison.OrdinalIgnoreCase) && File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    logger.LogInformation("Deleting old laser game recording {Path}.", path);
                    TryDelete(path);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't clear out old laser game recordings.");
        }
    }

    private void SetPending(int count)
    {
        lock (_stateLock)
        {
            _pendingUploads = Math.Max(0, count);
        }
    }

    private void SetMessageAndKeepMode(string message, bool isError)
    {
        lock (_stateLock)
        {
            SetMessage(message, isError);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't delete {Path}.", path);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        HttpClientHandler handler = new();

        if (bool.TryParse(Environment.GetEnvironmentVariable("LANYARD_CLIENT_ALLOW_INSECURE_SSL"), out bool insecure) && insecure)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable("LANYARD_SERVER_URL")!.TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private sealed class InlineProgress(Action<LaserReplayProgress> report) : IProgress<LaserReplayProgress>
    {
        public void Report(LaserReplayProgress value) => report(value);
    }
}
