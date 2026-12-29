using Lanyard.Shared.Contracts;
using Lanyard.Shared.Enum;

namespace Lanyard.Shared.Kiosk;

/// <summary>What can be picked for a self-test, and which kiosks can be asked for only part of one.</summary>
public static class SelfTestPicks
{
    /// <summary>The first kiosk version that tests only what was picked. Older ones test everything and beep.</summary>
    public const string MinimumClientVersion = "1.0.58";

    /// <summary>The parts with a check of their own, in the order they're listed.</summary>
    public static IReadOnlyList<SelfTestParts> Main { get; } =
        [SelfTestParts.Speakers, SelfTestParts.Lights, SelfTestParts.LaserTag, SelfTestParts.Shows, SelfTestParts.Screens, SelfTestParts.Camera];

    private const SelfTestParts All = SelfTestParts.Speakers | SelfTestParts.Lights | SelfTestParts.LaserTag | SelfTestParts.Shows
        | SelfTestParts.Screens | SelfTestParts.Camera | SelfTestParts.Beep | SelfTestParts.Flash;

    // What the kiosk app itself tests. For the camera it only sends which ones it has.
    public const SelfTestParts OnKiosk = All & ~SelfTestParts.Camera;

    public static bool IsSupportedBy(string? reportedClientVersion) =>
        ClientVersionFormat.TryNormalize(reportedClientVersion, out string version) && ClientVersionFormat.Compare(version, MinimumClientVersion) >= 0;

    /// <summary>Drops anything unknown, and a beep or flash whose own part isn't picked.</summary>
    public static SelfTestParts Clean(SelfTestParts parts)
    {
        parts &= All;

        if (!parts.HasFlag(SelfTestParts.Speakers))
        {
            parts &= ~SelfTestParts.Beep;
        }

        return parts.HasFlag(SelfTestParts.Lights) ? parts : parts & ~SelfTestParts.Flash;
    }

    /// <summary>The noticeable extra that belongs to a part, or None.</summary>
    public static SelfTestParts ExtraOf(SelfTestParts part) => part switch
    {
        SelfTestParts.Speakers => SelfTestParts.Beep,
        SelfTestParts.Lights => SelfTestParts.Flash,
        _ => SelfTestParts.None
    };

    /// <summary>The part whose picking makes a check run, or None for a check this doesn't know.</summary>
    public static SelfTestParts PartOf(string checkKey) => checkKey switch
    {
        SelfTestCheckKeys.AudioTone => SelfTestParts.Beep,
        SelfTestCheckKeys.DmxFlash => SelfTestParts.Flash,
        _ => SelfTestCheckKeys.GroupOf(checkKey) switch
        {
            SelfTestCheckKeys.GroupAudio => SelfTestParts.Speakers,
            SelfTestCheckKeys.GroupDmx => SelfTestParts.Lights,
            SelfTestCheckKeys.GroupCapture => SelfTestParts.LaserTag,
            SelfTestCheckKeys.GroupWebView2 => SelfTestParts.Shows,
            SelfTestCheckKeys.GroupDisplays => SelfTestParts.Screens,
            SelfTestCheckKeys.GroupCamera => SelfTestParts.Camera,
            _ => SelfTestParts.None
        }
    };
}
