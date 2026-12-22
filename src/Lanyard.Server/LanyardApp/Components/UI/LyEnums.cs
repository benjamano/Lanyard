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

/// <summary>The shape <c>LySkeleton</c> draws while something loads.</summary>
public enum LySkeletonShape
{
    Rows,
    Lines,
    Fields,
    Table,
    Tiles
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

/// <summary>
/// The Ly tone for a Fluent badge colour, so a status that already picks a <c>BadgeColor</c> for the
/// classic look (TimeOffStatus.Color(), ChecklistDisplay.StatusColor()) gives the same meaning in the preview.
/// </summary>
public static class LyBadgeColorExtensions
{
    public static LyTone ToLyTone(this Microsoft.FluentUI.AspNetCore.Components.BadgeColor color) => color switch
    {
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Brand => LyTone.Accent,
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Success => LyTone.Success,
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Warning => LyTone.Warning,
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Danger => LyTone.Danger,
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Important => LyTone.Danger,
        Microsoft.FluentUI.AspNetCore.Components.BadgeColor.Informative => LyTone.Info,
        _ => LyTone.Neutral
    };
}
