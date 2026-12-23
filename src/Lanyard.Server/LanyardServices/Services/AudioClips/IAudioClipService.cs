using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Speech;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Http;

namespace Lanyard.Application.Services.AudioClips;

/// <summary>Who may do what with audio clips; also used by the page's [Authorize] attribute.</summary>
public static class AudioClipRoles
{
    public const string CanPlayAudioClips = "CanPlayAudioClips";

    // Anyone who may play a clip; managing clips is Admin, or a Manager for their own location.
    public const string Play = "Admin,Manager," + CanPlayAudioClips;
}

/// <summary>What a person can set on a clip, on upload or edit.</summary>
/// <param name="LocationId">Null plays at every location (Admin only); otherwise only there.</param>
/// <param name="DuckToPercent">Null takes the company default (AudioClipDefaults).</param>
public sealed record AudioClipDetails(
    string Name,
    int? LocationId,
    int Volume = 100,
    int? DuckToPercent = null,
    int? FadeDownMs = null,
    int? FadeUpMs = null);

/// <summary>What a speech clip says, and the voice it says it in.</summary>
/// <param name="VoicePresetId">
/// A voice preset to speak with. When set, the preset's voice, speed and pitch are used and
/// <paramref name="Voice"/> is ignored.
/// </param>
/// <param name="FallbackText">
/// Required when <paramref name="Text"/> has live parts ({party.child-name}): what's said instead
/// when a part has nothing to say. It's what the stored audio says.
/// </param>
public sealed record AudioClipSpeech(string Text, SpeechVoiceSettings Voice, Guid? VoicePresetId = null, string? FallbackText = null)
{
    /// <summary>The words the stored audio says: the fallback when there are live parts.</summary>
    public string StoredText => SpeechTemplate.HasParts(Text) ? FallbackText ?? string.Empty : Text;
}

/// <summary>A kiosk a clip could be played on, for the Play dialog.</summary>
/// <param name="AudioClipsOn">Whether audio clips are switched on at the kiosk's location.</param>
public sealed record AudioClipKiosk(Guid Id, string Name, int? LocationId, string? LocationName, bool IsOnline, bool CanPlayClips, string? Version, bool AudioClipsOn = true);

/// <summary>An audio file already in the file manager that could become a clip.</summary>
public sealed record AudioClipFileOption(Guid Id, string FileName);

/// <summary>One line of the recent plays list.</summary>
public sealed record AudioClipPlaySummary(
    Guid Id,
    string ClipName,
    string KioskName,
    Infrastructure.Enum.AudioClipPlaySource Source,
    Infrastructure.Enum.AudioClipPlayStatus Status,
    string? Error,
    string? TriggeredBy,
    DateTime RequestedAtUtc,
    string? AnnouncementText = null);

/// <summary>
/// The audio clip library: upload, pick, edit and delete clips, and play or stop them on kiosks.
/// Every call takes the caller's LocationScope. An Admin can do anything in their company; a
/// Manager manages and plays clips for their own location (and plays company-wide ones there);
/// someone holding only CanPlayAudioClips plays clips at their own location.
/// </summary>
public interface IAudioClipService
{
    Task<Result<List<AudioClip>>> ListAsync(LocationScope scope);

    /// <summary>
    /// The clips a dashboard soundboard shows, by id, in no particular order; deleted ones are left
    /// out. Scoped to <paramref name="companyId"/> explicitly when given: a kiosk screen runs signed
    /// out as the system tenant, with no company filter of its own.
    /// </summary>
    Task<Result<List<AudioClip>>> GetByIdsAsync(IReadOnlyCollection<Guid> clipIds, int? companyId);

    Task<Result<AudioClip>> UploadAsync(LocationScope scope, IFormFile file, AudioClipDetails details, string userId, CancellationToken ct = default);

    Task<Result<AudioClip>> CreateFromFileAsync(LocationScope scope, Guid fileId, AudioClipDetails details, string userId, CancellationToken ct = default);

    Task<Result<AudioClip>> UpdateAsync(LocationScope scope, Guid clipId, AudioClipDetails details);

    /// <summary>
    /// Adds a clip that speaks typed text. The speech is rendered now and stored like an uploaded
    /// file, so it plays, schedules and automates exactly like any other clip.
    /// </summary>
    Task<Result<AudioClip>> CreateSpeechAsync(LocationScope scope, AudioClipSpeech speech, AudioClipDetails details, string userId, CancellationToken ct = default);

    /// <summary>
    /// Saves a speech clip's details and words. When the words or the voice changed it's rendered
    /// again; the new audio has a new file, so kiosks fetch it fresh, and the old one is deleted.
    /// </summary>
    Task<Result<AudioClip>> UpdateSpeechAsync(LocationScope scope, Guid clipId, AudioClipSpeech speech, AudioClipDetails details, string userId, CancellationToken ct = default);

    /// <summary>
    /// Renders the speech for listening to before saving. Returns the id to fetch it with from
    /// /api/speech/preview/{id}, which only this user can do, for ten minutes.
    /// </summary>
    Task<Result<Guid>> PreviewSpeechAsync(LocationScope scope, AudioClipSpeech speech, string userId, CancellationToken ct = default);

    IReadOnlyList<SpeechVoiceOption> ListVoices();

    /// <summary>
    /// Speaks every announcement that uses the preset again if it no longer sounds like the preset
    /// (after the preset changed, or a previous attempt failed part way). The caller must be able
    /// to manage the preset. Returns how many announcements were spoken again.
    /// </summary>
    Task<Result<int>> RerenderForPresetAsync(LocationScope scope, Guid presetId, string userId, CancellationToken ct = default);

    Task<Result<bool>> DeleteAsync(LocationScope scope, Guid clipId);

    Task<Result<List<AudioClipFileOption>>> ListAudioFilesAsync(LocationScope scope);

    Task<Result<List<AudioClipKiosk>>> ListKiosksAsync(LocationScope scope);

    Task<Result<List<AudioClipKioskOutcome>>> PlayAsync(LocationScope scope, Guid clipId, IReadOnlyCollection<Guid> clientIds, string userId);

    Task<Result<bool>> StopAsync(LocationScope scope, Guid clientId);

    Task<Result<List<AudioClipPlaySummary>>> ListRecentPlaysAsync(LocationScope scope, int take = 20);

    bool CanManage(LocationScope scope, int? locationId);
}
