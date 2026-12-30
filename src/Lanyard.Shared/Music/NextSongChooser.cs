namespace Lanyard.Shared.Music;

/// <summary>What to do about a song that finished with nothing after it.</summary>
public enum NextSongAction
{
    /// <summary>Nothing is waiting, or nobody can deal with it yet.</summary>
    Nothing,

    /// <summary>Tell the server the song ended, so it sends the next one.</summary>
    TellServer,

    /// <summary>Start one of the songs saved on the kiosk.</summary>
    PlaySavedSong,
}

/// <summary>
/// Decides who picks the song after one finishes: the server, or the kiosk from its saved songs.
/// </summary>
/// <remarks>
/// <para>
/// The server owns the playlist, so normally the kiosk reports that a song ended and the server
/// sends the next one. While the kiosk is offline it shuffles the songs it has saved instead.
/// Those used to be decided in two places, which went wrong in two ways:
/// </para>
/// <para>
/// A song that ended while the server couldn't be told was forgotten, so the music stayed off
/// until somebody pressed play: after a short gap such as a server release, or when the song
/// ended in the half minute before the kiosk noticed its network had gone.
/// </para>
/// <para>
/// In the seconds after the connection came back, the kiosk started a saved song and told the
/// server as well, so two songs were loaded at once and the player crashed.
/// </para>
/// <para>
/// Here a finished song stays waiting until something follows it: a song starting, the server
/// being told, or the music being stopped on purpose. <see cref="Next"/> hands that one song to
/// exactly one of the two. The kiosk calls it whenever something changes that could let the song
/// be dealt with: a song ending, going offline, handing back to the server, or reconnecting.
/// </para>
/// </remarks>
public sealed class NextSongChooser
{
    /// <summary>
    /// The server ignores a "song ended" soon after the last one, as the same one sent twice. After
    /// a very short song that would leave the music off, so the kiosk sends them this far apart.
    /// </summary>
    public static readonly TimeSpan BetweenSongEnds = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();

    private bool _kioskChooses;

    // Songs that ended on their own so far, and how many of them have had something follow.
    private long _ended;
    private long _followed;

    // How many had ended when the server last sent a song to load.
    private long _chosenAfter;

    // The finished song the server is being told about now, and the one a saved song was last
    // asked for, so neither is done twice for the same song.
    private long? _telling;
    private long? _askedKioskFor;

    /// <summary>True while the kiosk picks its own songs, from going offline until it hands back.</summary>
    public bool KioskChooses
    {
        get
        {
            lock (_lock)
            {
                return _kioskChooses;
            }
        }
    }

    /// <summary>True while a song has finished and nothing has followed it yet.</summary>
    public bool SongEndWaiting
    {
        get
        {
            lock (_lock)
            {
                return _followed < _ended;
            }
        }
    }

    /// <summary>A song played to its end on its own.</summary>
    public void SongEnded()
    {
        lock (_lock)
        {
            _ended++;
        }
    }

    /// <summary>A song started playing, whoever chose it, so no finished song is waiting.</summary>
    public void SongStarted() => NothingIsWaiting();

    /// <summary>The server stopped the music on purpose. A song that finished before that mustn't bring it back.</summary>
    public void StoppedOnPurpose() => NothingIsWaiting();

    /// <summary>
    /// The server sent a song to load. It may take a while to download, and telling the server about
    /// the last one meanwhile would skip it. If the kiosk goes offline before it starts, a saved song
    /// still follows.
    /// </summary>
    public void SomethingChosen()
    {
        lock (_lock)
        {
            _chosenAfter = _ended;
        }
    }

    private void NothingIsWaiting()
    {
        lock (_lock)
        {
            _followed = _ended;
        }
    }

    /// <summary>
    /// The kiosk has gone offline. It picks its own songs from here if music is playing, or if a
    /// song ended that the server never heard about. A venue whose music was off stays quiet.
    /// </summary>
    /// <returns>True when the kiosk now picks its own songs.</returns>
    public bool GoOffline(bool playingNow)
    {
        lock (_lock)
        {
            _kioskChooses = playingNow || _followed < _ended;
            _askedKioskFor = null;

            return _kioskChooses;
        }
    }

    /// <summary>The connection has stayed up, so the server picks again.</summary>
    /// <returns>True when the kiosk had been picking its own songs.</returns>
    public bool BackOnline()
    {
        lock (_lock)
        {
            bool kioskChose = _kioskChooses;
            _kioskChooses = false;

            return kioskChose;
        }
    }

    /// <summary>
    /// What to do now about a finished song. Anything other than <see cref="NextSongAction.Nothing"/>
    /// is handed out once: follow <see cref="NextSongAction.TellServer"/> with
    /// <see cref="ServerTold"/> or <see cref="ServerNotTold"/>.
    /// </summary>
    /// <param name="canTellServer">
    /// True when the kiosk is connected and has sent its status on this connection. A server that
    /// has just restarted doesn't know the kiosk's queue until then, and would do nothing.
    /// </param>
    public NextSongAction Next(bool canTellServer)
    {
        lock (_lock)
        {
            if (_followed >= _ended)
            {
                return NextSongAction.Nothing;
            }

            if (_kioskChooses)
            {
                // One try per finished song. If nothing is saved, it waits for the server.
                if (_askedKioskFor == _ended)
                {
                    return NextSongAction.Nothing;
                }

                _askedKioskFor = _ended;

                // Takes the place of a song the server sent. If none starts, the server is told after all.
                _chosenAfter = 0;

                return NextSongAction.PlaySavedSong;
            }

            if (!canTellServer || _telling is not null || _chosenAfter >= _ended)
            {
                return NextSongAction.Nothing;
            }

            _telling = _ended;

            return NextSongAction.TellServer;
        }
    }

    /// <summary>The server has been told, so what plays next is up to it.</summary>
    public void ServerTold()
    {
        lock (_lock)
        {
            if (_telling is long told)
            {
                _followed = Math.Max(_followed, told);
            }

            _telling = null;
        }
    }

    /// <summary>The server wasn't told after all. The song keeps waiting, unless something has followed it.</summary>
    public void ServerNotTold()
    {
        lock (_lock)
        {
            _telling = null;
        }
    }
}
