using Lanyard.Infrastructure.Enum;
using System.ComponentModel.DataAnnotations;

namespace Lanyard.Infrastructure.Models;

/// <summary>
/// A saved way of speaking, such as "Arena announcer" or "Party host": a voice, how fast and how
/// high it speaks, and (from the effects PR) what it sounds like it's coming through. Typed
/// announcements can use one, and editing it speaks every announcement that uses it again.
/// </summary>
public class VoicePreset : ICompanyOwned
{
    public const int NameMaxLength = 100;

    public Guid Id { get; set; }
    public int CompanyId { get; set; }

    [Required]
    [StringLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    // Null means every location in the company, as for audio clips; otherwise only clips at that
    // location can use it, and only that location's managers can change it.
    public int? LocationId { get; set; }
    public Location? Location { get; set; }

    public SpeechEngineKind Engine { get; set; } = SpeechEngineKind.Piper;

    [Required]
    [StringLength(AudioClip.SpeechVoiceIdMaxLength)]
    public string VoiceId { get; set; } = string.Empty;

    // 1 = normal; 0.5 is half speed, 2 twice as fast.
    public double Rate { get; set; } = 1.0;

    // Semitones up (positive) or down (negative) from the voice's own pitch.
    public int Pitch { get; set; }

    // The effects chain, as JSON. Empty until effects arrive.
    public string EffectsJson { get; set; } = "[]";

    public DateTime CreateDate { get; set; }
    public DateTime? UpdateDate { get; set; }
    public DateTime? DeleteDate { get; set; }

    // Nullable so a GDPR erasure can clear it.
    public string? CreatedByUserId { get; set; }
    public UserProfile? CreatedByUser { get; set; }
}
