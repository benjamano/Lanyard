namespace Lanyard.App.Components.AudioClips;

/// <summary>How speed and pitch read beside their sliders and in lists.</summary>
public static class SpeechLabels
{
    public static string Rate(int percent) => percent == 100 ? "Normal" : $"{percent / 100.0:0.##}×";

    public static string Pitch(int semitones) => semitones switch
    {
        0 => "Normal",
        > 0 => $"+{semitones} higher",
        _ => $"{semitones} lower"
    };
}
