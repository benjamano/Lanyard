using System.Text.Json;
using Lanyard.Shared.Audio;

namespace Lanyard.Application.Services.Speech;

/// <summary>The effects a voice preset can have, with their names, and how they're stored.</summary>
public static class SpeechEffectCatalogue
{
    public static readonly IReadOnlyList<(SpeechEffect Effect, string Name, string Description)> Effects =
    [
        (SpeechEffect.ArenaEcho, "Arena echo", "Big repeats and a long echo, like a sports hall PA"),
        (SpeechEffect.HallReverb, "Hall reverb", "A warm room behind the voice"),
        (SpeechEffect.Radio, "Radio", "Thin and crackly, like a walkie-talkie or tannoy"),
        (SpeechEffect.Robot, "Robot", "Metallic and buzzing")
    ];

    public static string NameOf(SpeechEffect effect) =>
        Effects.FirstOrDefault(x => x.Effect == effect).Name ?? effect.ToString();

    /// <summary>A preset's EffectsJson as effects; anything unreadable or unknown is left out.</summary>
    public static IReadOnlyList<SpeechEffect> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Select(name => Enum.TryParse(name, out SpeechEffect effect) && Enum.IsDefined(effect) ? effect : (SpeechEffect?)null)
                .OfType<SpeechEffect>()
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // Stored by name, so reordering the enum can never change a saved preset.
    public static string Serialize(IEnumerable<SpeechEffect> effects) =>
        JsonSerializer.Serialize(effects.Distinct().Select(x => x.ToString()).ToList());
}

/// <summary>A ready-made preset to start from.</summary>
public sealed record VoicePresetTemplate(string Name, string VoiceId, double Rate, int Pitch, SpeechEffect? Effect);

public static class VoicePresetTemplates
{
    public static readonly IReadOnlyList<VoicePresetTemplate> All =
    [
        new("Arena announcer", "piper-vctk-p254", 0.9, -2, SpeechEffect.ArenaEcho),
        new("Party host", "piper-vctk-p228", 1.05, 1, SpeechEffect.HallReverb),
        new("Radio", "piper-vctk-p243", 1.0, 0, SpeechEffect.Radio),
        new("Robot", "piper-vctk-p226", 0.95, -1, SpeechEffect.Robot)
    ];
}
