namespace Lanyard.Shared.Projection.Shows;

// Stored as ints. Numbers are explicit so a value can be added without moving the others; never
// renumber one that has shipped. Shared with the kiosk's offline player, which renders scenes too.

/// <summary>How a scene's screen is divided into slots. See <see cref="SceneLayouts"/>.</summary>
public enum SceneLayout
{
    Full = 0,
    SplitLeftRight = 1,
    LowerThird = 2,
    LShape = 3,
    PictureInPicture = 4,
    Grid2x2 = 5,
}

public enum SceneBackgroundKind
{
    None = 0,
    Colour = 1,
    Image = 2,
    Video = 3,
}

public enum SceneTransition
{
    Cut = 0,
    Fade = 1,
    Slide = 2,
    Zoom = 3,
}

/// <summary>What moves a show on from a scene.</summary>
public enum SceneAdvanceKind
{
    /// <summary>After the scene's duration.</summary>
    AfterTime = 0,

    /// <summary>When the scene's video finishes (its background video, or else its first video layer).</summary>
    VideoEnds = 1,

    /// <summary>When a laser game event happens (the old Wait for Game step).</summary>
    GameEvent = 2,

    /// <summary>Only when someone presses Next (or an automation or button skips).</summary>
    Manual = 3,
}

public enum SceneLayerKind
{
    Text = 0,
    Title = 1,
    Image = 2,
    Video = 3,
    Dashboard = 4,
    Camera = 5,
    Clock = 6,
    Countdown = 7,
    QrCode = 8,
    Slideshow = 9,
}

public enum ShowRevisionState
{
    Draft = 0,
    Published = 1,

    /// <summary>A published revision that a newer publish replaced. Kept for history.</summary>
    Superseded = 2,
}

public enum SceneTextSize
{
    Auto = 0,
    Small = 1,
    Medium = 2,
    Large = 3,
    Huge = 4,
}

public enum SceneTextAlign
{
    Centre = 0,
    Left = 1,
    Right = 2,
}

public enum SceneClockFormat
{
    /// <summary>14:05</summary>
    Time = 0,

    /// <summary>14:05:09</summary>
    TimeWithSeconds = 1,

    /// <summary>Sat 28 Nov, 14:05</summary>
    DateAndTime = 2,
}

public enum SceneImageFit
{
    Cover = 0,
    Contain = 1,
}

/// <summary>How a triggered show (a button, an automation) repeats before handing the screen back.</summary>
public enum ShowTriggerRepeat
{
    /// <summary>As before triggers had a choice: the screen's own repeat setting if it has this show, otherwise once.</summary>
    AsScreenIsSetUp = 0,
    Once = 1,
    LoopUntilStopped = 2,
}

/// <summary>Whether a triggered show can cut into another triggered show that's playing.</summary>
public enum ShowTriggerPriority
{
    Normal = 0,

    /// <summary>Can't be cut into by a Normal trigger.</summary>
    High = 1,
}
