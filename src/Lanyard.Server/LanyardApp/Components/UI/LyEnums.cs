namespace Lanyard.App.Components.UI;

public enum LyVariant
{
    Secondary,
    Primary,
    Ghost,
    Danger
}

public enum LySize
{
    Small,
    Medium,
    Large
}

public enum LyTone
{
    Neutral,
    Accent,
    Success,
    Warning,
    Danger,
    Info
}

internal static class LyToneExtensions
{
    public static string CssSuffix(this LyTone tone) => tone.ToString().ToLowerInvariant();

    public static string Icon(this LyTone tone) => tone switch
    {
        LyTone.Success => "circle-check",
        LyTone.Warning => "triangle-exclamation-point",
        LyTone.Danger => "circle-exclamation-point",
        _ => "info"
    };
}
