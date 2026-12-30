using System.ComponentModel.DataAnnotations;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.Infrastructure.Models;

// A "show" is a ProjectionProgram row: the row (and its Guid) is kept so every kiosk assignment,
// automation action, button and widget that points at a program keeps working. What a show plays
// is a list of scenes held in revisions: one Draft that the editor changes, and the Published one
// that screens play. Publishing copies the draft into a new Published revision and marks the old
// one Superseded, so a published revision never changes once screens are playing it.
//
// The old ProjectionProgramSteps tables are left in place for one release so a rollback still has
// them; ShowConversionService builds the first revisions from them.

public class ShowRevision
{
    public Guid Id { get; set; }

    public Guid ProjectionProgramId { get; set; }
    public ProjectionProgram? ProjectionProgram { get; set; }

    public ShowRevisionState State { get; set; }

    /// <summary>Counts up with each publish, so screens can tell a new revision from the one they have.</summary>
    public int RevisionNumber { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>When the draft was last saved; a draft saved after the published revision has unpublished changes.</summary>
    public DateTime UpdatedUtc { get; set; }

    public DateTime? PublishedUtc { get; set; }

    [MaxLength(450)]
    public string? PublishedByUserId { get; set; }

    /// <summary>True for revisions built from the old steps tables, rather than saved in the editor.</summary>
    public bool ConvertedFromSteps { get; set; }

    public bool IsActive { get; set; } = true;

    public virtual List<ShowScene> Scenes { get; set; } = [];
}

public class ShowScene
{
    public Guid Id { get; set; }

    public Guid ShowRevisionId { get; set; }
    public ShowRevision? ShowRevision { get; set; }

    public int SortOrder { get; set; }

    [MaxLength(100)]
    public string? Name { get; set; }

    public SceneLayout Layout { get; set; }

    public SceneBackgroundKind BackgroundKind { get; set; }

    /// <summary>A CSS hex colour, for a Colour background (and behind an image that doesn't fill).</summary>
    [MaxLength(16)]
    public string? BackgroundColour { get; set; }

    /// <summary>A FileMetadata id, for an Image or Video background.</summary>
    public Guid? BackgroundFileId { get; set; }

    /// <summary>0 to 100, for a Video background.</summary>
    public int BackgroundVolume { get; set; } = 100;

    public bool BackgroundLoop { get; set; } = true;

    /// <summary>
    /// When the previous scene has the same background video, keep it playing from where it is
    /// (or on its last frame) instead of starting it again. Converted Delay and Wait for Game
    /// steps use it, as the old screen simply stayed as it was while they held.
    /// </summary>
    public bool ContinuePreviousBackground { get; set; }

    public SceneTransition Transition { get; set; }
    public int TransitionMilliseconds { get; set; } = 600;

    public SceneAdvanceKind AdvanceKind { get; set; }

    /// <summary>How long the scene shows for AfterTime; how long it shows at least for the other kinds is not limited by this.</summary>
    public int DurationMilliseconds { get; set; } = 10000;

    /// <summary>For GameEvent: the wait's settings as JSON (event, laser kiosk, seconds left, give up after).</summary>
    public string? AdvanceSettingsJson { get; set; }

    /// <summary>
    /// "Show this scene only when…": the same conditions as a dashboard widget's (WidgetShowConditions
    /// JSON). A scene whose conditions don't hold is skipped. Null always shows.
    /// </summary>
    public string? ConditionsJson { get; set; }

    /// <summary>What the scene sets off when it starts (a list of <see cref="SceneCue"/>, see <see cref="SceneCues"/>). Null for nothing.</summary>
    public string? CuesJson { get; set; }

    public bool IsActive { get; set; } = true;

    public virtual List<ShowSceneLayer> Layers { get; set; } = [];
}

public class ShowSceneLayer
{
    public Guid Id { get; set; }

    public Guid ShowSceneId { get; set; }
    public ShowScene? ShowScene { get; set; }

    /// <summary>Which of the layout's slots this fills (see SceneLayouts).</summary>
    public int Slot { get; set; }

    public SceneLayerKind Kind { get; set; }

    /// <summary>The kind's settings record (see SceneLayerSettings) as JSON.</summary>
    public string SettingsJson { get; set; } = "{}";

    public bool IsActive { get; set; } = true;
}
