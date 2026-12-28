using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Lanyard.Shared.Diagnostics;

public sealed record KioskLogWriterOptions
{
    public int KeepDays { get; init; } = KioskLogFiles.KeepDays;

    /// <summary>Past this, only warnings and errors go in the day's file.</summary>
    public long MaxBytesPerDay { get; init; } = 20L * 1024 * 1024;

    /// <summary>Past this, nothing more goes in the day's file.</summary>
    public long MaxBytesPerDayWithWarnings { get; init; } = 25L * 1024 * 1024;

    /// <summary>With less than this free, old files are deleted if that makes enough room; if not, writing stops.</summary>
    public long MinimumFreeBytes { get; init; } = 1024L * 1024 * 1024;

    public int QueueCapacity { get; init; } = 5000;

    public TimeSpan RetryAfterFailure { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Keeps the kiosk's log on disk, so it survives a restart. <see cref="Add"/> is called by every
/// logger in the kiosk, on whichever thread is logging, so it only puts the line in a queue: one
/// background task does all the file work. When the disk is full, a file is locked or the queue is,
/// lines are lost and counted, and nothing else on the kiosk notices. Callers must redact first.
/// </summary>
/// <remarks>This class can't log its own problems: that would call straight back into it.</remarks>
public sealed class KioskLogWriter
{
    public const int MaxMessageLength = 2000;
    public const int MaxExceptionLength = 8000;

    private const string OwnCategory = "Lanyard.Client.Log";

    private static readonly TimeSpan HousekeepingEvery = TimeSpan.FromMinutes(1);

    // How much a power cut can cost: Windows may hold on to anything newer than the last flush.
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _directory;
    private readonly KioskLogWriterOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<long?> _freeBytes;
    private readonly Action<string> _prepareDirectory;
    private readonly Channel<Line> _queue;
    private readonly Task _writing;

    private long _lost;

    // Only the writing task touches these.
    private FileStream? _file;
    private DateOnly _fileDay;
    private DateTime? _pausedUntilUtc;
    private DateTime? _housekeptUtc;
    private DateTime? _flushedUtc;
    private bool _unflushed;
    private bool _diskFull;

    /// <param name="prepareDirectory">Makes the folder, with whatever access rights it needs. Nothing is written if it throws.</param>
    /// <param name="freeBytes">Free space where the log is kept, or null when that can't be told.</param>
    public KioskLogWriter(string directory, KioskLogWriterOptions? options = null, TimeProvider? time = null, Func<long?>? freeBytes = null, Action<string>? prepareDirectory = null)
    {
        _directory = directory;
        _options = options ?? new KioskLogWriterOptions();
        _time = time ?? TimeProvider.System;
        _freeBytes = freeBytes ?? (() => DiskSpace.FreeBytes(directory));
        _prepareDirectory = prepareDirectory ?? (path => Directory.CreateDirectory(path));

        _queue = Channel.CreateBounded<Line>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _writing = Task.Run(RunAsync);
    }

    public string FolderPath => _directory;

    /// <summary>Lines lost since the last time the file said so.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>Queues a line. Never blocks, never throws.</summary>
    public void Add(DateTime timestampUtc, string level, string category, string message, string? exception = null)
    {
        if (!_queue.Writer.TryWrite(new Line(timestampUtc, level, category, message, exception)))
        {
            Interlocked.Increment(ref _lost);
        }
    }

    /// <summary>Writes what's queued and closes the file, for when the kiosk app is closing. Gives up after <paramref name="wait"/>.</summary>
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
            // With something written but not yet on the disk, a quiet kiosk mustn't leave it there.
            if (_unflushed && await Task.WhenAny(waiting, Task.Delay(FlushEvery)) != waiting)
            {
                FlushToDisk();
                continue;
            }

            if (!await waiting)
            {
                break;
            }

            WriteQueued();
            waiting = _queue.Reader.WaitToReadAsync().AsTask();
        }

        CloseFile();
    }

    private void WriteQueued()
    {
        int taken = 0;
        bool urgent = false;

        try
        {
            KeepHouse();

            while (_queue.Reader.TryRead(out Line? line))
            {
                taken++;

                if (_diskFull || _time.GetUtcNow().UtcDateTime < _pausedUntilUtc)
                {
                    Interlocked.Increment(ref _lost);
                    taken = 0;
                    continue;
                }

                OpenFor(DateOnly.FromDateTime(line.TimestampUtc));
                ReportLost();

                if (_file!.Length >= LimitFor(line.Level))
                {
                    Interlocked.Increment(ref _lost);
                }
                else
                {
                    Write(line);
                    urgent |= IsProblem(line.Level);
                    _unflushed = true;
                }

                taken = 0;
            }

            // Problems straight away, as the power may be about to go. The rest now and then: it's slow.
            if (urgent || !(_time.GetUtcNow().UtcDateTime - _flushedUtc < FlushEvery))
            {
                FlushToDisk();
            }
        }
        catch (Exception)
        {
            // Full, locked, unplugged or not allowed. The line being written is the one that's lost.
            Interlocked.Add(ref _lost, taken);
            CloseFile();
            _pausedUntilUtc = _time.GetUtcNow().UtcDateTime + _options.RetryAfterFailure;
        }
    }

    private void FlushToDisk()
    {
        _unflushed = false;
        _flushedUtc = _time.GetUtcNow().UtcDateTime;

        try
        {
            _file?.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It's still in Windows' own cache, which writes it when it can.
        }
    }

    private long LimitFor(string level) =>
        IsProblem(level) ? _options.MaxBytesPerDayWithWarnings : _options.MaxBytesPerDay;

    private static bool IsProblem(string level) => level is "Warning" or "Error" or "Critical";

    private void OpenFor(DateOnly day)
    {
        if (_file != null && _fileDay == day)
        {
            return;
        }

        CloseFile();
        _prepareDirectory(_directory);

        // Readable while it's being written, and deletable, so nothing that looks at it gets in the way.
        FileStream file = new(KioskLogFiles.PathFor(_directory, day), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);

        try
        {
            // A power cut can leave half a line. Ending it keeps the next one readable.
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);

                if (file.ReadByte() != '\n')
                {
                    file.WriteByte((byte)'\n');
                }
            }
        }
        catch
        {
            file.Dispose();
            throw;
        }

        _file = file;
        _fileDay = day;
    }

    // Said in the log itself, so a gap in it doesn't look like a quiet kiosk.
    private void ReportLost()
    {
        long lost = Lost;

        // The day's file being full loses lines one by one; there's no room to say so each time.
        if (lost == 0 || _file!.Length >= _options.MaxBytesPerDay)
        {
            return;
        }

        Write(new Line(_time.GetUtcNow().UtcDateTime, "Warning", OwnCategory, $"Log lines lost before this one: {lost}.", null));
        Interlocked.Add(ref _lost, -lost);
    }

    private void Write(Line line)
    {
        string text = Truncate(line.Message, MaxMessageLength);

        if (!string.IsNullOrEmpty(line.Exception))
        {
            text += Environment.NewLine + Truncate(line.Exception, MaxExceptionLength);
        }

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new KioskLogEntry(line.TimestampUtc, line.Level, line.Category, text), Json);

        // In one write, so a crash can only cut off the last line.
        byte[] whole = new byte[json.Length + 1];
        json.CopyTo(whole, 0);
        whole[^1] = (byte)'\n';

        // The end can have moved: a kiosk app that's closing overlaps for a moment with the next one.
        _file!.Seek(0, SeekOrigin.End);
        _file.Write(whole);
    }

    private void KeepHouse()
    {
        DateTime now = _time.GetUtcNow().UtcDateTime;

        if (now - _housekeptUtc < HousekeepingEvery)
        {
            return;
        }

        _housekeptUtc = now;

        DateOnly today = DateOnly.FromDateTime(now);
        List<(DateOnly Day, string Path)> old = [.. KioskLogFiles.List(_directory).Where(x => x.Day < today)];

        foreach ((DateOnly day, string path) in old.ToList())
        {
            if (day <= today.AddDays(-_options.KeepDays))
            {
                TryDelete(path);
                old.Remove((day, path));
            }
        }

        // Only if that would be enough. If something else has filled the disk, the history is worth more
        // than the little room it takes.
        if (BytesShort() is long needed and > 0 && old.Sum(x => LengthOf(x.Path)) >= needed)
        {
            foreach ((DateOnly _, string path) in old)
            {
                TryDelete(path);

                if (BytesShort() <= 0)
                {
                    break;
                }
            }
        }

        _diskFull = BytesShort() > 0;
    }

    // Zero when the free space can't be told, so the log is still written.
    private long BytesShort() => _freeBytes() is long free ? _options.MinimumFreeBytes - free : 0;

    private static long LengthOf(string path)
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

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again in a minute.
        }
    }

    private void CloseFile()
    {
        try
        {
            _file?.Dispose();
        }
        catch (IOException)
        {
            // Flushing to a full disk fails again on the way out.
        }

        _file = null;
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length] + "…";

    private sealed record Line(DateTime TimestampUtc, string Level, string Category, string Message, string? Exception);
}
