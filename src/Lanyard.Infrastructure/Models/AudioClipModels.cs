using Lanyard.Infrastructure.Enum;
using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// The company-wide defaults for how far, and how quickly, the music dips under a clip. A clip
/// can override each of them.
/// </summary>
public static class AudioClipDefaults
{
    public const int DuckToPercent = 20;
    public const int FadeDownMs = 500;
    public const int FadeUpMs = 1500;
}

/// <summary>
/// A short recording played over the kiosk music: a closing-time call, a birthday jingle, a safety
/// message. Not called an announcement, because Announcement is already the staff notice board.
/// </summary>
public class AudioClip : ICompanyOwned
{
    public const int NameMaxLength = 100;
    public const int SpeechTextMaxLength = 500;
    public const int SpeechVoiceIdMaxLength = 100;

    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    [Required]
    [StringLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    // The audio itself, kept in the file store like any other upload. Only ever null on a deleted
    // clip whose file has since been deleted from the file manager.
    public Guid? FileMetadataId { get; set; }
    public FileMetadata? FileMetadata { get; set; }

    public double DurationSeconds { get; set; }

    public AudioClipKind Kind { get; set; } = AudioClipKind.File;

    // Speech clips only: what is said, and by which voice. The rendered audio is FileMetadata, made
    // again whenever any of these change (SpeechRenderKey tells when).
    [StringLength(SpeechTextMaxLength)]
    public string? SpeechText { get; set; }

    // What's said instead when the words have live parts ({party.child-name}) and one of them has
    // nothing to say right now, or the kiosk is too old for live announcements. It's what the
    // stored audio says, so it's ready to play straight away.
    [StringLength(SpeechTextMaxLength)]
    public string? SpeechFallbackText { get; set; }

    [StringLength(SpeechVoiceIdMaxLength)]
    public string? SpeechVoiceId { get; set; }

    // 1 = normal; 0.5 is half speed, 2 twice as fast.
    public double? SpeechRate { get; set; }

    // Semitones up (positive) or down (negative) from the voice's own pitch.
    public int? SpeechPitch { get; set; }

    // A voice preset to speak with instead of the voice settings above. When set, the preset's
    // voice, speed and pitch are what's spoken, and editing the preset speaks the clip again.
    public Guid? VoicePresetId { get; set; }
    public VoicePreset? VoicePreset { get; set; }

    // A hash of the text, voice and settings the stored audio was rendered from.
    [StringLength(64)]
    public string? SpeechRenderKey { get; set; }

    // Null means every location in the company; otherwise only that location's kiosks play it.
    public int? LocationId { get; set; }
    public Location? Location { get; set; }

    // 0-100: how loud the clip itself plays.
    public int Volume { get; set; } = 100;

    // Null takes the AudioClipDefaults value.
    public int? DuckToPercent { get; set; }
    public int? FadeDownMs { get; set; }
    public int? FadeUpMs { get; set; }

    public DateTime CreateDate { get; set; }
    public DateTime? UpdateDate { get; set; }
    public DateTime? DeleteDate { get; set; }

    // Nullable so a GDPR erasure can clear it (GdprService.AnonymizeAttributionAsync).
    public string? CreatedByUserId { get; set; }
    public UserProfile? CreatedByUser { get; set; }

    public int EffectiveDuckToPercent => DuckToPercent ?? AudioClipDefaults.DuckToPercent;
    public int EffectiveFadeDownMs => FadeDownMs ?? AudioClipDefaults.FadeDownMs;
    public int EffectiveFadeUpMs => FadeUpMs ?? AudioClipDefaults.FadeUpMs;
}

/// <summary>
/// One clip sent to one kiosk, and how it went: who asked, and whether it played.
/// </summary>
public class AudioClipPlay : ICompanyOwned
{
    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    // Null for a live announcement typed on the Announce page, which has no clip.
    public Guid? AudioClipId { get; set; }
    public AudioClip? AudioClip { get; set; }

    public Guid ClientId { get; set; }
    public Client? Client { get; set; }

    public AudioClipPlaySource Source { get; set; }

    // Set when a schedule played it.
    public Guid? AudioClipScheduleId { get; set; }
    public AudioClipSchedule? AudioClipSchedule { get; set; }

    // Set when a person pressed Play; nullable so a GDPR erasure can clear it.
    public string? TriggeredByUserId { get; set; }
    public UserProfile? TriggeredByUser { get; set; }

    public AudioClipPlayStatus Status { get; set; }

    [StringLength(500)]
    public string? Error { get; set; }

    public const int AnnouncementTextMaxLength = 300;

    // A live announcement's words, so a manager can see who said what over the speakers. Blanked
    // after 30 days by LiveAnnouncementRetentionHostedService.
    [StringLength(AnnouncementTextMaxLength)]
    public string? AnnouncementText { get; set; }

    public DateTime RequestedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
}

/// <summary>
/// Plays an audio clip on every kiosk at a location at a set time, or a number of minutes before
/// closing or after opening (from the location's opening hours), on chosen days. Times are UK
/// wall-clock time (see RotaTime).
/// </summary>
public class AudioClipSchedule : ICompanyOwned
{
    public const int NameMaxLength = 100;
    public const int MaxOffsetMinutes = 240;

    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    [Required]
    [StringLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    public Guid AudioClipId { get; set; }
    public AudioClip? AudioClip { get; set; }

    public int LocationId { get; set; }
    public Location? Location { get; set; }

    public AudioClipScheduleAnchor Anchor { get; set; }

    // Only for AtTime.
    public TimeOnly? TimeOfDay { get; set; }

    // Only for BeforeClosing and AfterOpening.
    public int OffsetMinutes { get; set; }

    // Same CSV format as AutomationRule.ScheduledDaysOfWeek (see AutomationScheduleDays). For a
    // closing or opening time, the day the location opens: Friday's late close counts as Friday.
    [MaxLength(20)]
    public string DaysOfWeek { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    // The last time it played (see AudioClipScheduleRules.OccurrenceKey), saved before the clip is
    // sent so a restart can never play the same occurrence twice.
    [MaxLength(64)]
    public string? LastFiredOccurrenceKey { get; set; }

    public DateTime CreateDate { get; set; }
    public DateTime? UpdateDate { get; set; }
    public DateTime? DeleteDate { get; set; }

    // Nullable so a GDPR erasure can clear it (GdprService.AnonymizeAttributionAsync).
    public string? CreatedByUserId { get; set; }
    public UserProfile? CreatedByUser { get; set; }
}
