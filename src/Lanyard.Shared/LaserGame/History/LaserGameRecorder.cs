using System.Net;
using System.Threading.Channels;
using Lanyard.Shared.Diagnostics;
using Lanyard.Shared.LaserGame.Capture;
using Lanyard.Shared.LaserGame.Pipeline;
using Microsoft.Extensions.Logging;

namespace Lanyard.Shared.LaserGame.History;

public interface ILaserGameRecorder
{
    /// <summary>
    /// Hands over one packet off the network, after the game state has seen it. Never blocks, never throws.
    /// </summary>
    /// <param name="inGame">Whether a real game is being played now. Never true for a replay.</param>
    void Add(DateTime capturedUtc, IPAddress? source, IPAddress? destination, ReadOnlySpan<byte> payload, bool inGame);

    string FolderPath { get; }

    /// <summary>Why games aren't being kept at the moment, worded for staff, or null.</summary>
    string? Problem { get; }

    /// <summary>Finishes the file being written, for when the kiosk app is closing. Gives up after <paramref name="wait"/>.</summary>
    void Complete(TimeSpan wait);
}

public sealed record LaserGameRecorderOptions
{
    public int KeepDays { get; init; } = LaserGameFiles.KeepDays;

    /// <summary>Across every game kept. A game is about 1 MB, so this is far more than 14 days of them.</summary>
    public long MaxTotalBytes { get; init; } = 1024L * 1024 * 1024;

    /// <summary>With less than this free, old games are deleted if that makes enough room; if not, recording stops.</summary>
    public long MinimumFreeBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>A file this big is finished and another started.</summary>
    public long MaxBytesPerFile { get; init; } = 10L * 1024 * 1024;

    /// <summary>How much from before a game is kept with it.</summary>
    public TimeSpan Before { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxPacketsBefore { get; init; } = 1000;

    /// <summary>How long recording goes on after the game ends, for the final scores.</summary>
    public TimeSpan After { get; init; } = PacketCaptureRules.NextGameGracePeriod;

    /// <summary>A game with nothing heard for this long is over: the control box was switched off, say.</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan TickEvery { get; init; } = TimeSpan.FromSeconds(1);
    public int QueueCapacity { get; init; } = 10_000;
}

/// <summary>
/// Records every laser game without being asked. <see cref="Add"/> runs on the packet capture thread, so
/// it only copies the packet into a queue; one background task does the rest. A full disk or a failed
/// write costs recordings and nothing else, and it knows nothing of the recordings people make
/// (<see cref="LaserCaptureRecorder"/>) or of replays, so none of them can disturb another.
/// Packets carry two times. When they were captured says how far apart they were; when they were handed
/// over says when that was, because the capture's clock drifts away from the PC's over days.
/// </summary>
public sealed class LaserGameRecorder : ILaserGameRecorder
{
    private static readonly TimeSpan HousekeepingEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FlushToDiskEvery = TimeSpan.FromSeconds(5);

    private const string DiskFull = "The kiosk's disk is nearly full, so laser games aren't being kept.";
    private const string CantWrite = "The kiosk couldn't write to its disk, so laser games aren't being kept.";

    private readonly string _directory;
    private readonly string? _clientVersion;
    private readonly LaserGameRecorderOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<long?> _freeBytes;
    private readonly Action<string> _prepareDirectory;
    private readonly Channel<Packet> _queue;
    private readonly Task _writing;

    private long _dropped;
    private volatile string? _problem;

    // Only the writing task touches these.
    private readonly Queue<Packet> _before = new();
    private Recording? _current;
    private DateTime? _pausedUntilUtc;
    private DateTime? _housekeptUtc;
    private bool _wentQuiet;

    /// <param name="prepareDirectory">Makes the folder, with whatever access rights it needs. Nothing is kept if it throws.</param>
    /// <param name="freeBytes">Free space where games are kept, or null when that can't be told.</param>
    public LaserGameRecorder(
        string directory, string? clientVersion, ILogger<LaserGameRecorder> logger, LaserGameRecorderOptions? options = null,
        TimeProvider? time = null, Func<long?>? freeBytes = null, Action<string>? prepareDirectory = null)
    {
        _directory = directory;
        _clientVersion = clientVersion;
        _logger = logger;
        _options = options ?? new LaserGameRecorderOptions();
        _time = time ?? TimeProvider.System;
        _freeBytes = freeBytes ?? (() => DiskSpace.FreeBytes(directory));
        _prepareDirectory = prepareDirectory ?? (path => Directory.CreateDirectory(path));

        _queue = Channel.CreateBounded<Packet>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _writing = Task.Run(RunAsync);
    }

    public string FolderPath => _directory;

    public string? Problem => _problem;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public void Add(DateTime capturedUtc, IPAddress? source, IPAddress? destination, ReadOnlySpan<byte> payload, bool inGame)
    {
        if (!payload.IsEmpty && !_queue.Writer.TryWrite(new Packet(UtcNow, capturedUtc, source, destination, payload.ToArray(), inGame)))
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    public void Complete(TimeSpan wait)
    {
        _queue.Writer.TryComplete();

        try
        {
            _writing.Wait(wait);
        }
        catch (AggregateException)
        {
            // Closing anyway.
        }
    }

    private async Task RunAsync()
    {
        Task<bool> waiting = _queue.Reader.WaitToReadAsync().AsTask();

        while (true)
        {
            // Ticks too, because a game can be over with no packet to say so, and old games go on quiet days.
            if (waiting.IsCompleted || await Task.WhenAny(waiting, Task.Delay(_options.TickEvery)) == waiting)
            {
                if (!await waiting)
                {
                    break;
                }

                while (_queue.Reader.TryRead(out Packet? packet))
                {
                    await TryAsync(() => HandleAsync(packet));
                }

                waiting = _queue.Reader.WaitToReadAsync().AsTask();
            }

            await TryAsync(TickAsync);
        }

        await TryAsync(FinishAsync);
    }

    private async Task TryAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            // Full, locked, unplugged or not allowed. What's already in the file can still be read.
            _logger.LogWarning(ex, "Couldn't record a laser game; trying again in {Seconds} seconds", _options.RetryAfterFailure.TotalSeconds);
            _problem = CantWrite;
            _pausedUntilUtc = UtcNow + _options.RetryAfterFailure;
            await CloseAsync();
        }
    }

    private async Task HandleAsync(Packet packet)
    {
        if (_current is Recording open && (packet.ArrivedUtc - open.EndedUtc > _options.After || (packet.InGame && open.EndedUtc != null)))
        {
            await FinishAsync();
        }

        if (_current == null)
        {
            Remember(packet);

            // A control box switched off mid-game leaves the kiosk thinking it's still on, so its first
            // packet the next morning isn't a game unless it says so.
            _wentQuiet &= packet.InGame && !LaserPacketPipeline.StartsAGame(LaserPacketDecoder.Decode(packet.Payload));

            if (packet.InGame && !_wentQuiet && !(UtcNow < _pausedUntilUtc))
            {
                await StartAsync(packet);
            }

            return;
        }

        await WriteAsync(_current, packet);

        if (_current.EndedUtc == null && !packet.InGame)
        {
            _current.EndedUtc = packet.ArrivedUtc;
            _current.EndedMs = _current.LastOffsetMs;
        }

        if (_current.Writer.BytesWritten >= _options.MaxBytesPerFile)
        {
            await FinishAsync();
        }
    }

    private void Remember(Packet packet)
    {
        _before.Enqueue(packet);

        while (_before.Count > _options.MaxPacketsBefore || packet.CapturedUtc - _before.Peek().CapturedUtc > _options.Before)
        {
            _before.Dequeue();
        }
    }

    private async Task StartAsync(Packet first)
    {
        if (!KeepHouse())
        {
            // Looked at again in a while, not for every packet of the game.
            _pausedUntilUtc = UtcNow + _options.RetryAfterFailure;
            return;
        }

        _prepareDirectory(_directory);

        DateTime firstCapturedUtc = _before.Peek().CapturedUtc;
        DateTime recordedAtUtc = first.ArrivedUtc - (first.CapturedUtc - firstCapturedUtc);
        DateTime startedUtc = first.ArrivedUtc.AddTicks(-(first.ArrivedUtc.Ticks % TimeSpan.TicksPerSecond));

        // Only when a big file was split within a second of starting.
        while (File.Exists(LaserGameFiles.PathFor(_directory, startedUtc)))
        {
            startedUtc = startedUtc.AddSeconds(1);
        }

        FileStream file = new(LaserGameFiles.PathFor(_directory, startedUtc), FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
        _current = new Recording(file, new LaserCaptureWriter(file), firstCapturedUtc, Interlocked.Read(ref _dropped)) { LastPacketUtc = first.ArrivedUtc };

        await _current.Writer.WriteHeaderAsync(new LaserCaptureHeader { RecordedAtUtc = recordedAtUtc, ClientVersion = _clientVersion, Mode = "Automatic" }, CancellationToken.None);

        while (_before.TryDequeue(out Packet? earlier))
        {
            await WriteAsync(_current, earlier);
        }

        _problem = null;
        _logger.LogInformation("Recording laser game {GameId}", LaserGameFiles.IdFor(startedUtc));
    }

    private static async Task WriteAsync(Recording recording, Packet packet)
    {
        bool masked = LaserPacketMask.Apply(packet.Payload);

        if (!LaserPacketDescriber.Describe(packet.Payload).Recognised)
        {
            recording.Unrecognised++;
        }

        // Capture timestamps can step back a hair between interrupts; time in the file never does.
        recording.LastOffsetMs = Math.Max(recording.LastOffsetMs, recording.OffsetMs(packet.CapturedUtc));

        await recording.Writer.WritePacketAsync(
            new LaserCapturePacket(recording.LastOffsetMs, packet.Source?.ToString(), packet.Destination?.ToString(), packet.Payload) { Masked = masked }, CancellationToken.None);

        recording.Packets++;
        recording.LastPacketUtc = packet.ArrivedUtc;
    }

    private async Task TickAsync()
    {
        DateTime now = UtcNow;

        if (_current is Recording recording)
        {
            if (now - recording.LastPacketUtc > _options.Silence || now - recording.EndedUtc > _options.After)
            {
                _wentQuiet = recording.EndedUtc == null;
                await FinishAsync();
            }
            else if (recording.FlushedPackets != recording.Packets)
            {
                await recording.Writer.FlushAsync(CancellationToken.None);
                recording.FlushedPackets = recording.Packets;

                if (!(now - recording.FlushedToDiskUtc < FlushToDiskEvery))
                {
                    recording.File.Flush(flushToDisk: true);
                    recording.FlushedToDiskUtc = now;
                }
            }
        }

        if (!(now - _housekeptUtc < HousekeepingEvery) && !KeepHouse() && _current != null)
        {
            _pausedUntilUtc = now + _options.RetryAfterFailure;
            await FinishAsync();
        }
    }

    private async Task FinishAsync()
    {
        if (_current is not Recording recording)
        {
            return;
        }

        await recording.Writer.WriteFooterAsync(new LaserCaptureFooter
        {
            Packets = recording.Packets,
            Dropped = Interlocked.Read(ref _dropped) - recording.DroppedBefore,
            DurationMs = recording.LastOffsetMs,
            Games = 1,
            GameEndedMs = recording.EndedMs,
            Unrecognised = recording.Unrecognised,
        }, CancellationToken.None);

        await CloseAsync();
    }

    private async Task CloseAsync()
    {
        Recording? recording = _current;
        _current = null;

        try
        {
            if (recording != null)
            {
                await recording.Writer.DisposeAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Flushing to a full disk fails again on the way out.
        }
    }

    // False when there isn't room to record.
    private bool KeepHouse()
    {
        DateTime now = UtcNow;
        _housekeptUtc = now;

        List<(DateTime StartedUtc, string Path)> files = [.. LaserGameFiles.List(_directory).Where(x => x.Path != _current?.File.Name)];
        long total = files.Sum(x => DiskSpace.LengthOf(x.Path));

        foreach ((DateTime startedUtc, string path) in files.ToList())
        {
            if (now - startedUtc > TimeSpan.FromDays(_options.KeepDays) || total > _options.MaxTotalBytes)
            {
                total -= DiskSpace.LengthOf(path);
                DiskSpace.TryDelete(path);
                files.Remove((startedUtc, path));
            }
        }

        bool hasRoom = DiskSpace.MakeRoom([.. files.Select(x => x.Path)], _freeBytes, _options.MinimumFreeBytes);

        // Kept right between games too, when nothing else would notice that it's changed.
        if (!hasRoom)
        {
            _problem = DiskFull;
        }
        else if (_problem == DiskFull || (_problem == CantWrite && CanWrite()))
        {
            _problem = null;
        }

        return hasRoom;
    }

    private bool CanWrite()
    {
        try
        {
            _prepareDirectory(_directory);
            using FileStream probe = new(Path.Combine(_directory, "check.tmp"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed record Packet(DateTime ArrivedUtc, DateTime CapturedUtc, IPAddress? Source, IPAddress? Destination, byte[] Payload, bool InGame);

    private sealed class Recording(FileStream file, LaserCaptureWriter writer, DateTime firstCapturedUtc, long droppedBefore)
    {
        public FileStream File => file;
        public LaserCaptureWriter Writer => writer;
        public long DroppedBefore => droppedBefore;

        public long Packets { get; set; }
        public long FlushedPackets { get; set; }
        public long Unrecognised { get; set; }
        public long LastOffsetMs { get; set; }
        public DateTime LastPacketUtc { get; set; }
        public DateTime? EndedUtc { get; set; }
        public long? EndedMs { get; set; }
        public DateTime? FlushedToDiskUtc { get; set; }

        public long OffsetMs(DateTime utc) => Math.Max(0, (utc - firstCapturedUtc).Ticks / TimeSpan.TicksPerMillisecond);
    }
}
