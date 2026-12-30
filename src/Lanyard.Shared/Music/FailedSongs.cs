namespace Lanyard.Shared.Music;

/// <summary>What to do after a song that couldn't be played.</summary>
public enum AfterFailedSong
{
    /// <summary>Somebody stopped the music or chose something else meanwhile.</summary>
    Nothing,

    /// <summary>Carry on as if the song had ended.</summary>
    NextSong,

    /// <summary>Too many in a row, so the fault is unlikely to be the songs. Leave the music off.</summary>
    GiveUp,
}

/// <summary>
/// Keeps one bad song file from stopping the music, and a whole playlist of them from being raced
/// through for ever.
/// </summary>
/// <param name="wait">How long after a failure the next song follows.</param>
public sealed class FailedSongs(TimeSpan? wait = null)
{
    /// <summary>This many in a row, with no music heard in between, and it gives up.</summary>
    public const int GiveUpAfter = 3;

    /// <summary>A song that got this far was heard, so it doesn't count towards giving up.</summary>
    public static readonly TimeSpan Heard = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The server ignores a "song ended" within two seconds of the last one, as the same one sent
    /// twice, so songs that fail at once have to be further apart than that.
    /// </summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _wait = wait ?? DefaultWait;
    private readonly object _lock = new();
    private int _inARow;
    private long _choices;

    /// <summary>A song played for at least <see cref="Heard"/>, whether it ended or was changed.</summary>
    public void MusicHeard()
    {
        lock (_lock)
        {
            _inARow = 0;
        }
    }

    /// <summary>The music was started, paused or stopped, or another song loaded.</summary>
    public void SomebodyChose()
    {
        lock (_lock)
        {
            _choices++;
        }
    }

    /// <summary>A song failed after playing for <paramref name="played"/>. Answers when it's time to act on it.</summary>
    public async Task<AfterFailedSong> FailedAsync(TimeSpan played)
    {
        long choices;

        lock (_lock)
        {
            _inARow = played >= Heard ? 1 : _inARow + 1;

            if (_inARow >= GiveUpAfter)
            {
                _inARow = 0;
                return AfterFailedSong.GiveUp;
            }

            choices = _choices;
        }

        return await NothingChosenSinceAsync(choices, _wait) ? AfterFailedSong.NextSong : AfterFailedSong.Nothing;
    }

    /// <summary>
    /// A good song that lasted only <paramref name="played"/> has ended. The server would take its end
    /// for a repeat of the last one, so this waits until it won't.
    /// </summary>
    /// <returns>False if somebody stopped the music or chose something else meanwhile.</returns>
    public Task<bool> ShortSongEndedAsync(TimeSpan played)
    {
        long choices;

        lock (_lock)
        {
            choices = _choices;
        }

        return NothingChosenSinceAsync(choices, played < _wait ? _wait - played : TimeSpan.Zero);
    }

    private async Task<bool> NothingChosenSinceAsync(long choices, TimeSpan wait)
    {
        await Task.Delay(wait);

        lock (_lock)
        {
            return _choices == choices;
        }
    }
}
