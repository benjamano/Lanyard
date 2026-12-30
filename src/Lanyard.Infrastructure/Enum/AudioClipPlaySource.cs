namespace Lanyard.Infrastructure.Enum;

// Stored, so never renumber.
/// <summary>What asked for an audio clip to play.</summary>
public enum AudioClipPlaySource
{
    Manual = 1,
    Schedule = 2,
    Automation = 3,

    /// <summary>Typed on the Announce page and spoken straight away, with no clip behind it.</summary>
    Live = 4,

    /// <summary>A show's scene.</summary>
    Show = 5
}
