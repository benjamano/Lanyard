namespace Lanyard.Shared.SignalR;

/// <summary>
/// Hub method names used by both the server and the kiosk client. A name that differs between
/// the two sides silently drops the call, so new names live here rather than as string literals
/// on each side. Never rename one: kiosks in the field still use the old value until they update.
/// </summary>
public static class ClientHubMethods
{
    /// <summary>Server to kiosk, client result: returns a <c>ClientLogTailDTO</c>.</summary>
    public const string RequestLogTail = "RequestLogTail";

    /// <summary>Kiosk to server: sends a <c>LaserGameStatusDTO</c> with the live laser game state.</summary>
    public const string UpdateLaserGameStatus = "UpdateLaserGameStatus";

    /// <summary>
    /// Server to kiosk: sends a <c>ZoneScoreboardSettingsDTO</c>, on every connect and whenever an
    /// Admin saves the kiosk's zone scoreboard settings.
    /// </summary>
    public const string ReceiveZoneScoreboardSettings = "ReceiveZoneScoreboardSettings";

    /// <summary>Server to kiosk: play an <c>AudioClipPlayCommand</c> over the music, ducking it.</summary>
    public const string PlayAudioClip = "PlayAudioClip";

    /// <summary>Server to kiosk: stop the clip with this play id (Guid.Empty stops whatever is playing).</summary>
    public const string StopAudioClip = "StopAudioClip";

    /// <summary>
    /// Server to kiosk: the <c>AudioClipPlayCommand</c>s (PlayId empty) of the clips scheduled at the
    /// kiosk's location, to download ahead so they start on time.
    /// </summary>
    public const string PrefetchAudioClips = "PrefetchAudioClips";

    /// <summary>Kiosk to server: an <c>AudioClipPlaybackReport</c> each time a clip's playback moves on.</summary>
    public const string AudioClipPlaybackChanged = "AudioClipPlaybackChanged";
    /// <summary>Server to kiosk, client result: returns a list of <c>ClientProjectionWindowDTO</c>.</summary>
    public const string ListProjectionWindows = "ListProjectionWindows";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>ClientScreenshotRequestDTO</c> and returns a
    /// <c>ClientScreenshotDTO</c>. One call per screen, so each reply stays under the hub's size limit.
    /// </summary>
    public const string CaptureProjectionWindow = "CaptureProjectionWindow";

    /// <summary>
    /// Kiosk to server, returns a <c>KioskMediaTokenDTO</c>: a short-lived token for the song and
    /// audio-clip URLs the kiosk streams from, which can't carry its credential in a header.
    /// Empty for a kiosk still on the old shared secret.
    /// </summary>
    public const string IssueMediaToken = "IssueMediaToken";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>KioskSelfTestRequestDTO</c>, checks the kiosk's
    /// audio, DMX, packet capture and WebView2, and returns a <c>KioskSelfTestResultDTO</c>.
    /// </summary>
    public const string RunSelfTest = "RunSelfTest";

    /// <summary>
    /// Server to kiosk: sends a <c>MusicEqualiserSettings</c> (bass, mid and treble in dB), on every
    /// connect and whenever staff change the kiosk's equaliser. Kiosks before 1.0.48 ignore it.
    /// </summary>
    public const string ReceiveEqualiserSettings = "ReceiveEqualiserSettings";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>DisplayIdentifyRequestDTO</c>, shows a numbered
    /// overlay on every screen for a few seconds, and returns a <c>DisplayIdentifyResultDTO</c>
    /// listing the screens. Kiosks before 1.0.49 have no handler, which reaches the server as a
    /// HubException.
    /// </summary>
    public const string IdentifyDisplays = "IdentifyDisplays";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>StartPacketRecordingRequestDTO</c>, starts
    /// recording the laser game's control box packets, and returns a
    /// <c>PacketCaptureCommandResultDTO</c>. Kiosks before 1.0.51 have no handler.
    /// </summary>
    public const string StartPacketRecording = "StartPacketRecording";

    /// <summary>Server to kiosk, client result: stops recording; returns a <c>PacketCaptureCommandResultDTO</c>.</summary>
    public const string StopPacketRecording = "StopPacketRecording";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>StartPacketReplayRequestDTO</c>, downloads that
    /// recording from File Manager and replays it into the kiosk's game pipeline. Returns a
    /// <c>PacketCaptureCommandResultDTO</c> once the replay has started, or why it couldn't.
    /// </summary>
    public const string StartPacketReplay = "StartPacketReplay";

    /// <summary>Server to kiosk, client result: stops a replay; returns a <c>PacketCaptureCommandResultDTO</c>.</summary>
    public const string StopPacketReplay = "StopPacketReplay";

    /// <summary>
    /// Kiosk to server: sends a <c>PacketCaptureStateDTO</c> whenever recording or replay starts,
    /// stops or moves on. The server takes the kiosk from the connection, never from the DTO.
    /// </summary>
    public const string ReportPacketCaptureState = "ReportPacketCaptureState";

    /// <summary>
    /// Server to kiosk, client result: takes a <c>KioskHistoryRequestDTO</c> and returns whether the
    /// kiosk will look for it. The answer comes separately with <see cref="SendKioskHistory"/>, because
    /// the kiosk handles the server's messages one at a time and music and lights mustn't wait for a
    /// search. Kiosks before 1.0.57 have no handler, which reaches the server as a HubException.
    /// </summary>
    public const string RequestKioskHistory = "RequestKioskHistory";

    /// <summary>Kiosk to server: the <c>KioskHistoryReplyDTO</c> for a <see cref="RequestKioskHistory"/>.</summary>
    public const string SendKioskHistory = "SendKioskHistory";
}
