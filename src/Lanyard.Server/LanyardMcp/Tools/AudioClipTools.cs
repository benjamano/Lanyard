using System.ComponentModel;
using System.Diagnostics;
using Lanyard.Application.Services.AudioClips;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Projection.Shows;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.AudioClips;
using Lanyard.Shared.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record ClipInfo(
    Guid ClipId, string Name, string Kind, double Seconds, int? LocationId, string? Location, int Volume, int MusicDipsToPercent, int FadeDownMs, int FadeUpMs,
    string? Words, string? WordsInstead, string? VoiceId, double? Speed, int? Pitch, Guid? VoicePresetId, string? VoicePreset, bool YouCanChangeIt);

public record ClipList(List<ClipInfo> Clips);

public record ClipKioskInfo(Guid KioskId, string Kiosk, int? LocationId, string? Location, bool Ready, string? WhyNot, bool ReadyForAnnouncements, string? PlayingNow);

public record ClipKioskList(List<ClipKioskInfo> Kiosks);

public record ClipPlayInfo(string When, string Clip, string Kiosk, string PlayedBy, string? Person, string Status, string? Problem, string? Words);

public record ClipPlayList(List<ClipPlayInfo> Plays);

public record ClipKioskOutcome(Guid KioskId, string Kiosk, string Status, string? Problem);

public record ClipPlayResult(List<ClipKioskOutcome> Kiosks);

public record ClipStopResult(Guid KioskId, bool Stopped, string? StillPlaying);

public record ClipFileInfo(Guid FileId, string FileName);

public record ClipFileList(int Total, List<ClipFileInfo> Files);

public record ClipRemoved(Guid ClipId, string Name);

// The Audio clips page. The service checks who may manage a clip and which kiosks a person may play on,
// but only that a location is active, so every location goes through AgentCaller first.
[McpServerToolType]
[Authorize(Roles = AudioClipRoles.Play)]
[RequiresFeature(CompanyFeature.AudioClips)]
public class AudioClipTools(IAudioClipService clips, IAudioClipPlaybackService playback, IShowCueService showCues, AgentCaller caller)
{
    private const int MaxFiles = 200;

    // Base64 is a third bigger than the file, and has to fit in one request.
    private const int MaxUploadMegabytes = 20;
    private const int MaxNameFromWords = 40;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

    [McpServerTool(Name = "lanyard_clips_list", Title = "List audio clips", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Audio clips and typed announcements that can be played over the music. A clip with no location can be used at every location.")]
    public async Task<ClipList> ListAsync([Description("Part of a clip's name. Leave out for every clip.")] string? search = null)
    {
        LocationScope scope = await caller.GetScopeAsync();

        return new ClipList([.. AgentCaller.Unwrap(await clips.ListAsync(scope))
            .Where(x => string.IsNullOrWhiteSpace(search) || x.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(x => Describe(x, scope))]);
    }

    [McpServerTool(Name = "lanyard_clips_kiosks", Title = "Kiosks that can play clips", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The kiosks you can play clips on, whether each is ready, and the clip it is playing now. Live announcements need a newer kiosk app, so check readyForAnnouncements for lanyard_announce.")]
    public async Task<ClipKioskList> KiosksAsync() =>
        new([.. AgentCaller.Unwrap(await clips.ListKiosksAsync(await caller.GetScopeAsync())).Select(x =>
        {
            string? whyNot = !x.AudioClipsOn ? "Audio clips are off at its location"
                : !x.IsOnline ? "Offline"
                : !x.CanPlayClips ? "Its kiosk app needs updating"
                : null;

            return new ClipKioskInfo(x.Id, x.Name, x.LocationId, x.LocationName, whyNot is null, whyNot, whyNot is null && CanAnnounce(x), playback.GetNowPlaying(x.Id)?.ClipName);
        })]);

    [McpServerTool(Name = "lanyard_clips_recent", Title = "Recent clip plays", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Clips and live announcements played lately, newest first, with who or what played them and whether they worked.")]
    public async Task<ClipPlayList> RecentAsync([Description("1 to 100")] int take = 20) =>
        new([.. AgentCaller.Unwrap(await clips.ListRecentPlaysAsync(await caller.GetScopeAsync(), take)).Select(x => new ClipPlayInfo(
            RotaTime.ToVenueLocal(x.RequestedAtUtc).ToString("yyyy-MM-dd HH:mm"), x.ClipName, x.KioskName, x.Source.ToString(), x.TriggeredBy, x.Status.ToString(), x.Error, x.AnnouncementText))]);

    [McpServerTool(Name = "lanyard_clips_play", Title = "Play an audio clip", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Plays a clip out loud in the venue, straight away, on the kiosks you choose. The music dips while it plays, and it cuts off any clip "
        + "already playing there. Check lanyard_clips_recent to see whether it finished.")]
    public async Task<ClipPlayResult> PlayAsync(Guid clipId, [Description("From lanyard_clips_kiosks.")] Guid[] kioskIds)
    {
        if (kioskIds.Length == 0)
        {
            throw new McpException("Choose at least one kiosk.");
        }

        return DescribeOutcomes(AgentCaller.Unwrap(await clips.PlayAsync(await caller.GetScopeAsync(), clipId, [.. kioskIds.Distinct()], await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_clips_stop", Title = "Stop a clip", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops the clip or announcement playing on a kiosk. The music comes back up. If stopped is false, the kiosk hasn't confirmed it yet.")]
    public async Task<ClipStopResult> StopAsync(Guid kioskId, CancellationToken cancellationToken)
    {
        AgentCaller.Unwrap(await clips.StopAsync(await caller.GetScopeAsync(), kioskId));

        // It counts as playing until the kiosk says it has stopped.
        long started = Stopwatch.GetTimestamp();

        while (playback.GetNowPlaying(kioskId) is not null && Stopwatch.GetElapsedTime(started) < StopTimeout)
        {
            await Task.Delay(100, cancellationToken);
        }

        string? still = playback.GetNowPlaying(kioskId)?.ClipName;

        return new ClipStopResult(kioskId, still is null, still);
    }

    [McpServerTool(Name = "lanyard_clips_files", Title = "Files that can be clips", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Audio already in Files that lanyard_clips_add_from_file can make a clip from. Shows up to 200; search to narrow it down.")]
    public async Task<ClipFileList> FilesAsync([Description("Part of a file name.")] string? search = null)
    {
        List<AudioClipFileOption> files = [.. AgentCaller.Unwrap(await clips.ListAudioFilesAsync(await caller.GetScopeAsync()))
            .Where(x => string.IsNullOrWhiteSpace(search) || x.FileName.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))];

        return new ClipFileList(files.Count, [.. files.Take(MaxFiles).Select(x => new ClipFileInfo(x.Id, x.FileName))]);
    }

    [McpServerTool(Name = "lanyard_clips_add_from_file", Title = "Make a clip from a file", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Makes a clip from audio already in Files, up to 25 MB and 5 minutes. Adding it doesn't play it.")]
    public async Task<ClipInfo> AddFromFileAsync(
        [Description("From lanyard_clips_files.")] Guid fileId,
        string name,
        [Description("The only location that can use it. Leave out for your current location.")] int? locationId = null,
        [Description("true for a clip every location can use. Admins only.")] bool everyLocation = false,
        [Description("0 to 100")] int volume = 100,
        [Description("How quiet the music goes while it plays, 0 (silent) to 100. Usually 20.")] int? musicDipsToPercent = null,
        [Description("0 to 10000")] int? fadeDownMs = null,
        [Description("0 to 10000")] int? fadeUpMs = null)
    {
        LocationScope scope = await caller.GetScopeAsync();

        // The service would take any file in the company; the page only offers these.
        if (AgentCaller.Unwrap(await clips.ListAudioFilesAsync(scope)).All(x => x.Id != fileId))
        {
            throw new McpException("That file can't be made into a clip. Call lanyard_clips_files to see the ones that can.");
        }

        AudioClipDetails details = new(name, await PlaceAsync(locationId, everyLocation), volume, musicDipsToPercent, fadeDownMs, fadeUpMs);

        return await LoadInfoAsync(scope, AgentCaller.Unwrap(await clips.CreateFromFileAsync(scope, fileId, details, await caller.GetUserIdAsync())).Id);
    }

    [McpServerTool(Name = "lanyard_clips_upload", Title = "Upload an audio clip", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Adds a clip from an MP3, WAV or M4A file, up to 20 MB and 5 minutes. It isn't added to the music library, and adding it doesn't play it.")]
    public async Task<ClipInfo> UploadAsync(
        [Description("With its extension, such as closing.mp3")] string fileName,
        [Description("The file's bytes as base64.")] string contentBase64,
        [Description("Leave out to use the file name.")] string? name = null,
        [Description("The only location that can use it. Leave out for your current location.")] int? locationId = null,
        [Description("true for a clip every location can use. Admins only.")] bool everyLocation = false,
        [Description("0 to 100")] int volume = 100,
        [Description("How quiet the music goes while it plays, 0 (silent) to 100. Usually 20.")] int? musicDipsToPercent = null,
        [Description("0 to 10000")] int? fadeDownMs = null,
        [Description("0 to 10000")] int? fadeUpMs = null)
    {
        // Checked before decoding, so a huge file is never unpacked in memory.
        if (contentBase64.Length / 4 * 3L > MaxUploadMegabytes * 1024L * 1024L)
        {
            throw new McpException($"Clips can be at most {MaxUploadMegabytes} MB this way. Upload it to Files in Lanyard, then use lanyard_clips_add_from_file.");
        }

        byte[] bytes;

        try
        {
            bytes = Convert.FromBase64String(contentBase64);
        }
        catch (FormatException)
        {
            throw new McpException("contentBase64 isn't valid base64.");
        }

        // Only the name: an agent's path means nothing here.
        string file = Path.GetFileName(fileName.Replace('\\', '/'));

        if (AudioClipFormats.ExtensionOf(file) is null)
        {
            throw new McpException("fileName must end in .mp3, .wav or .m4a.");
        }

        LocationScope scope = await caller.GetScopeAsync();
        AudioClipDetails details = new(
            string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file) : name,
            await PlaceAsync(locationId, everyLocation), volume, musicDipsToPercent, fadeDownMs, fadeUpMs);

        using MemoryStream stream = new(bytes, writable: false);
        FormFile form = new(stream, 0, bytes.Length, "file", file) { Headers = new HeaderDictionary(), ContentType = AudioClipFormats.ContentTypeFor(file) };

        return await LoadInfoAsync(scope, AgentCaller.Unwrap(await clips.UploadAsync(scope, form, details, await caller.GetUserIdAsync())).Id);
    }

    [McpServerTool(Name = "lanyard_clips_add_announcement", Title = "Save a typed announcement", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Saves an announcement, spoken by a computer voice, as a clip to play, schedule or use in automation later. Saving it doesn't play it. "
        + "To say something once, now, use lanyard_announce. Get voices, presets and live parts from lanyard_voices_list.")]
    public async Task<ClipInfo> AddAnnouncementAsync(
        [Description("What it says, up to 500 characters. Can include live parts such as {party.child-name}.")] string words,
        [Description("What it says when a live part has nothing to say. Needed when words has a live part.")] string? wordsInstead = null,
        [Description("A saved voice. Give this or voiceId.")] Guid? voicePresetId = null,
        string? voiceId = null,
        [Description("0.5 to 2, 1 being normal. Not with a preset.")] double? speed = null,
        [Description("-12 to 12. Not with a preset.")] int? pitch = null,
        [Description("Leave out to use the start of the words.")] string? name = null,
        [Description("The only location that can use it. Leave out for your current location.")] int? locationId = null,
        [Description("true for an announcement every location can use. Admins only.")] bool everyLocation = false,
        [Description("0 to 100")] int volume = 100,
        [Description("How quiet the music goes while it plays, 0 (silent) to 100. Usually 20.")] int? musicDipsToPercent = null,
        [Description("0 to 10000")] int? fadeDownMs = null,
        [Description("0 to 10000")] int? fadeUpMs = null)
    {
        // Before the name, which comes from these words when it's left out.
        if (SpeechTemplate.Validate(words, wordsInstead) is string invalid)
        {
            throw new McpException(invalid);
        }

        LocationScope scope = await caller.GetScopeAsync();
        AudioClipSpeech speech = new(words, VoiceChoice.From(clips.ListVoices(), voicePresetId, voiceId, speed, pitch), voicePresetId, wordsInstead);
        AudioClipDetails details = new(
            string.IsNullOrWhiteSpace(name) ? NameFromWords(SpeechTemplate.HasParts(words) ? wordsInstead : words) : name,
            await PlaceAsync(locationId, everyLocation), volume, musicDipsToPercent, fadeDownMs, fadeUpMs);

        return await LoadInfoAsync(scope, AgentCaller.Unwrap(await clips.CreateSpeechAsync(scope, speech, details, await caller.GetUserIdAsync())).Id);
    }

    [McpServerTool(Name = "lanyard_clips_update", Title = "Change a clip", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Changes a clip's details, or a typed announcement's words and voice. Only what you pass is changed. Schedules and automation rules that use the "
        + "clip play the new version. The audio of an uploaded clip can't be changed: add a new clip instead.")]
    public async Task<ClipInfo> UpdateAsync(
        Guid clipId,
        string? name = null,
        [Description("Limit it to this location.")] int? locationId = null,
        [Description("true to let every location use it. Admins only.")] bool everyLocation = false,
        [Description("0 to 100")] int? volume = null,
        [Description("How quiet the music goes while it plays, 0 (silent) to 100.")] int? musicDipsToPercent = null,
        [Description("0 to 10000")] int? fadeDownMs = null,
        [Description("0 to 10000")] int? fadeUpMs = null,
        [Description("true to put the music dip and fades back to the usual ones.")] bool usualDip = false,
        [Description("Announcements only: what it says.")] string? words = null,
        [Description("Announcements only: what it says when a live part has nothing to say.")] string? wordsInstead = null,
        [Description("Announcements only: a saved voice.")] Guid? voicePresetId = null,
        [Description("Announcements only: a voice to use instead of a preset.")] string? voiceId = null,
        [Description("Announcements only: 0.5 to 2. Not with a preset.")] double? speed = null,
        [Description("Announcements only: -12 to 12. Not with a preset.")] int? pitch = null)
    {
        if (usualDip && (musicDipsToPercent ?? fadeDownMs ?? fadeUpMs) is not null)
        {
            throw new McpException("usualDip can't go with a dip or fade.");
        }

        LocationScope scope = await caller.GetScopeAsync();
        AudioClip clip = await LoadAsync(scope, clipId);

        AudioClipDetails details = new(
            name ?? clip.Name,
            everyLocation || locationId is not null ? await PlaceAsync(locationId, everyLocation) : clip.LocationId,
            volume ?? clip.Volume,
            usualDip ? null : musicDipsToPercent ?? clip.DuckToPercent,
            usualDip ? null : fadeDownMs ?? clip.FadeDownMs,
            usualDip ? null : fadeUpMs ?? clip.FadeUpMs);

        bool voiceChanges = voiceId is not null || speed is not null || pitch is not null;

        if (words is null && wordsInstead is null && voicePresetId is null && !voiceChanges)
        {
            AgentCaller.Unwrap(await clips.UpdateAsync(scope, clipId, details));
        }
        else
        {
            if (clip.Kind != AudioClipKind.Speech)
            {
                throw new McpException("This clip is an audio file, so it has no words or voice to change.");
            }

            if (clip.VoicePresetId is not null && voicePresetId is null && voiceId is null && voiceChanges)
            {
                throw new McpException("This announcement uses a voice preset, which sets its speed and pitch. Give voiceId to use a voice of its own.");
            }

            Guid? preset = voicePresetId ?? (voiceChanges ? null : clip.VoicePresetId);
            SpeechVoiceSettings voice = preset is not null && !voiceChanges
                ? new SpeechVoiceSettings(clip.SpeechVoiceId ?? SpeechVoiceCatalogue.DefaultVoiceId)
                : VoiceChoice.From(clips.ListVoices(), voicePresetId, voiceId ?? clip.SpeechVoiceId, speed ?? clip.SpeechRate, pitch ?? clip.SpeechPitch);

            AudioClipSpeech speech = new(words ?? clip.SpeechText ?? string.Empty, voice, preset, wordsInstead ?? clip.SpeechFallbackText);
            AgentCaller.Unwrap(await clips.UpdateSpeechAsync(scope, clipId, speech, details, await caller.GetUserIdAsync()));
        }

        return await LoadInfoAsync(scope, clipId);
    }

    [McpServerTool(Name = "lanyard_clips_remove", Title = "Delete a clip", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Authorize(Roles = "Admin,Manager")]
    [Description("Deletes a clip. This can't be undone. Schedules and automation rules that play it stop playing it. An uploaded file stays in Files.")]
    public async Task<ClipRemoved> RemoveAsync(Guid clipId, [Description("Delete it although a show uses it. That cue stops working.")] bool evenIfUsed = false)
    {
        LocationScope scope = await caller.GetScopeAsync();
        AudioClip clip = await LoadAsync(scope, clipId);
        await showCues.RefuseIfUsedAsync(SceneCueKind.Clip, clipId, evenIfUsed);
        AgentCaller.Unwrap(await clips.DeleteAsync(scope, clipId));

        return new ClipRemoved(clipId, clip.Name);
    }

    internal static ClipPlayResult DescribeOutcomes(List<AudioClipKioskOutcome> outcomes) =>
        new([.. outcomes.Select(x => new ClipKioskOutcome(x.ClientId, x.ClientName, x.Status.ToString(), x.Error))]);

    // The same check as the Announce page.
    private static bool CanAnnounce(AudioClipKiosk kiosk) =>
        ClientVersionFormat.TryNormalize(kiosk.Version, out string version)
        && ClientVersionFormat.Compare(version, SpeechAnnouncementRules.MinimumLiveClientVersion) >= 0;

    // Null means every location.
    private async Task<int?> PlaceAsync(int? locationId, bool everyLocation) => (locationId, everyLocation) switch
    {
        (not null, true) => throw new McpException("Give locationId or everyLocation, not both."),
        (_, true) => null,
        _ => await caller.ResolveLocationAsync(locationId)
    };

    private async Task<AudioClip> LoadAsync(LocationScope scope, Guid clipId) =>
        AgentCaller.Unwrap(await clips.ListAsync(scope)).FirstOrDefault(x => x.Id == clipId)
        ?? throw new McpException("There's no such clip. Call lanyard_clips_list to see them.");

    private async Task<ClipInfo> LoadInfoAsync(LocationScope scope, Guid clipId) => Describe(await LoadAsync(scope, clipId), scope);

    private ClipInfo Describe(AudioClip x, LocationScope scope) => new(
        x.Id, x.Name, x.Kind == AudioClipKind.Speech ? "Announcement" : "File", Math.Round(x.DurationSeconds, 1), x.LocationId, x.Location?.Name,
        x.Volume, x.EffectiveDuckToPercent, x.EffectiveFadeDownMs, x.EffectiveFadeUpMs,
        x.SpeechText, x.SpeechFallbackText, x.SpeechVoiceId, x.SpeechRate, x.SpeechPitch, x.VoicePresetId, x.VoicePreset?.Name,
        clips.CanManage(scope, x.LocationId));

    // As the page's dialog does when the name is left empty.
    private static string NameFromWords(string? words)
    {
        string text = words?.Trim() ?? string.Empty;

        return text.Length <= MaxNameFromWords ? text : text[..MaxNameFromWords].Trim() + "…";
    }
}
