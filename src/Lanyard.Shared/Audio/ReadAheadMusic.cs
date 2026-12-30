using System.Diagnostics;

namespace Lanyard.Shared.Audio;

/// <summary>A song being decoded. Only ever used by one thread at a time.</summary>
public interface IDecodedSong : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }

    /// <summary>Decodes the next samples, or returns 0 at the end of the song.</summary>
    int Read(float[] buffer, int offset, int count);

    void Seek(TimeSpan position);
}

/// <summary>
/// Decodes a song a few seconds ahead of the sound card on a thread of its own, so a slow disk, or
/// a decoder the PC had no time for, isn't heard.
/// </summary>
/// <remarks>
/// Only the decoded song is kept, before the equaliser and the volume, which are applied as the
/// sound card takes it. So however much is ready, those are still heard straight away.
///
/// The lock is only ever held for a moment, never while anything is decoded or copied. The decoder
/// runs at the same priority as the sound card's thread had when it did the decoding itself, so a
/// song still starts promptly on a busy PC, and the lock isn't left held by a thread that isn't run.
/// </remarks>
public sealed class ReadAheadMusic : IDisposable
{
    public static readonly TimeSpan DefaultAhead = TimeSpan.FromSeconds(5);

    // Slower than this is worth knowing about even when nobody heard it.
    public static readonly TimeSpan SlowDecode = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan PieceLength = TimeSpan.FromMilliseconds(100);

    private sealed class Piece(int size)
    {
        public float[] Samples { get; } = new float[size];
        public int Count { get; set; }
        public int Taken { get; set; }
    }

    private readonly IDecodedSong _song;
    private readonly Action<TimeSpan, TimeSpan>? _slowDecode;
    private readonly int _samplesPerSecond;
    private readonly Thread _thread;

    private readonly object _lock = new();
    private readonly Queue<Piece> _ready = [];
    private readonly Stack<Piece> _empty = [];
    private Piece? _playing;

    // True while the sound card's thread is copying from _playing, outside the lock.
    private bool _copying;
    private TimeSpan? _seekTo;
    private bool _ended;
    private Exception? _failure;

    // True once the sound card's thread has been told of _failure.
    private bool _failureThrown;
    private bool _disposed;

    private TimeSpan _startedAt;
    private long _samplesTaken;

    /// <param name="slowDecode">
    /// Told when a piece took longer than <see cref="SlowDecode"/>, and how much music was still
    /// ready when it finished. Not called when none was ready to begin with, as after a seek.
    /// </param>
    public ReadAheadMusic(IDecodedSong song, TimeSpan? ahead = null, Action<TimeSpan, TimeSpan>? slowDecode = null)
    {
        _song = song;
        _slowDecode = slowDecode;
        _samplesPerSecond = song.SampleRate * song.Channels;

        int pieceSize = Math.Max(1, (int)(song.SampleRate * PieceLength.TotalSeconds)) * song.Channels;
        int pieces = Math.Max(1, (int)Math.Ceiling((ahead ?? DefaultAhead) / PieceLength));

        for (int i = 0; i < pieces; i++)
        {
            _empty.Push(new Piece(pieceSize));
        }

        _thread = new Thread(Decode) { IsBackground = true, Name = "Music decoder", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    /// <summary>How far into the song the sound card has been given.</summary>
    public TimeSpan Position
    {
        get
        {
            lock (_lock)
            {
                return _startedAt + Length(_samplesTaken);
            }
        }
    }

    /// <summary>
    /// What is being heard, given how much the sound card has yet to play. Just after a seek that's
    /// the place it went to, although the last moment of the old place is still coming out.
    /// </summary>
    public TimeSpan HeardPosition(TimeSpan queued)
    {
        lock (_lock)
        {
            TimeSpan taken = Length(_samplesTaken);
            return _startedAt + (taken > queued ? taken - queued : TimeSpan.Zero);
        }
    }

    /// <summary>True once the sound card has been given the whole song.</summary>
    public bool PlayedToTheEnd
    {
        get
        {
            lock (_lock)
            {
                return _ended && _seekTo is null && _ready.Count == 0 && _playing is null;
            }
        }
    }

    /// <summary>How much of the song is decoded and waiting.</summary>
    public TimeSpan Ready
    {
        get
        {
            lock (_lock)
            {
                return ReadyLocked();
            }
        }
    }

    /// <summary>
    /// The next samples for the sound card. Fills the whole request unless the song ends, waiting
    /// for the decoder if it has to; <paramref name="waited"/> is how long that took. Returns 0
    /// once the song has ended or been let go of. Throws if it couldn't be decoded, and the read
    /// after that tries again, because the network may be back by then.
    /// </summary>
    public int Read(float[] buffer, int offset, int count, out TimeSpan waited)
    {
        int read = 0;
        waited = TimeSpan.Zero;

        lock (_lock)
        {
            if (_failureThrown)
            {
                _failureThrown = false;
                _failure = null;
                Monitor.PulseAll(_lock);
            }
        }

        while (read < count)
        {
            Piece piece;
            int from;
            int take;

            lock (_lock)
            {
                if (_playing is null && !_ready.TryDequeue(out _playing))
                {
                    if (_disposed)
                    {
                        return read;
                    }

                    if (_seekTo is null && _failure is not null)
                    {
                        _failureThrown = true;
                        throw new InvalidOperationException($"The song couldn't be decoded: {_failure.Message}", _failure);
                    }

                    if (_seekTo is null && _ended)
                    {
                        return read;
                    }

                    long started = Stopwatch.GetTimestamp();
                    Monitor.Wait(_lock);
                    waited += Stopwatch.GetElapsedTime(started);
                    continue;
                }

                piece = _playing;
                from = piece.Taken;
                take = Math.Min(count - read, piece.Count - piece.Taken);
                piece.Taken += take;
                _samplesTaken += take;
                _copying = true;
            }

            // Not Array.Copy: NAudio passes a byte array off as this buffer, and that checks the type.
            piece.Samples.AsSpan(from, take).CopyTo(buffer.AsSpan(offset + read, take));
            read += take;

            lock (_lock)
            {
                _copying = false;

                // A seek may have dropped this piece meanwhile; either way it's ours to hand back.
                if (piece.Taken == piece.Count || !ReferenceEquals(_playing, piece))
                {
                    if (ReferenceEquals(_playing, piece))
                    {
                        _playing = null;
                    }

                    _empty.Push(piece);
                    Monitor.PulseAll(_lock);
                }
            }
        }

        return read;
    }

    /// <summary>Drops everything decoded so far and carries on from <paramref name="position"/>.</summary>
    public void Seek(TimeSpan position)
    {
        lock (_lock)
        {
            while (_ready.TryDequeue(out Piece? piece))
            {
                _empty.Push(piece);
            }

            // If it's being copied from, whoever is copying hands it back.
            if (_playing is not null && !_copying)
            {
                _empty.Push(_playing);
            }

            _playing = null;
            _seekTo = position;
            _ended = false;
            _failure = null;
            _failureThrown = false;
            _startedAt = position;
            _samplesTaken = 0;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>
    /// Lets go of the song at once, and of its file as soon as the decoder has finished what it's
    /// doing. That's nearly always now, and never waited for longer than half a second.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _ready.Clear();
            _playing = null;
            Monitor.PulseAll(_lock);
        }

        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromMilliseconds(500));
        }
    }

    private TimeSpan ReadyLocked() =>
        Length(_ready.Sum(x => (long)x.Count) + (_playing is { } playing ? playing.Count - playing.Taken : 0));

    private TimeSpan Length(long samples) => TimeSpan.FromSeconds((double)samples / _samplesPerSecond);

    private void Decode()
    {
        try
        {
            while (DecodeNextPiece())
            {
            }
        }
        finally
        {
            _song.Dispose();
        }
    }

    // False when the song has been let go of.
    private bool DecodeNextPiece()
    {
        Piece? piece;
        TimeSpan? seekTo;
        bool musicWasReady;

        lock (_lock)
        {
            while (!_disposed && (_empty.Count == 0 || ((_ended || _failure is not null) && _seekTo is null)))
            {
                Monitor.Wait(_lock);
            }

            if (_disposed)
            {
                return false;
            }

            piece = _empty.Pop();
            seekTo = _seekTo;
            _seekTo = null;
            _ended = false;
            _failure = null;
            musicWasReady = _ready.Count > 0;
        }

        int count = 0;
        Exception? failure = null;
        long started = Stopwatch.GetTimestamp();

        try
        {
            if (seekTo is TimeSpan position)
            {
                _song.Seek(position);
            }

            count = _song.Read(piece.Samples, 0, piece.Samples.Length);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        TimeSpan took = Stopwatch.GetElapsedTime(started);
        TimeSpan ready = TimeSpan.Zero;
        bool wanted;

        lock (_lock)
        {
            // Somebody moved to another place while this was being decoded, so it isn't wanted.
            wanted = _seekTo is null && !_disposed;

            if (took >= SlowDecode)
            {
                ready = ReadyLocked();
            }

            if (wanted && count > 0)
            {
                piece.Count = count;
                piece.Taken = 0;
                _ready.Enqueue(piece);
            }
            else
            {
                _empty.Push(piece);
            }

            if (wanted)
            {
                _failure = failure;
                _ended = failure is null && count <= 0;
            }

            Monitor.PulseAll(_lock);
        }

        if (wanted && musicWasReady && took >= SlowDecode)
        {
            _slowDecode?.Invoke(took, ready);
        }

        return true;
    }
}
