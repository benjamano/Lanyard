namespace Lanyard.Shared.Projection.Shows;

public sealed record SceneLayoutDescriptor(SceneLayout Layout, string DisplayName, string Description, IReadOnlyList<string> SlotNames)
{
    public int SlotCount => SlotNames.Count;
}

/// <summary>
/// The layout presets a scene can use, and the names of their slots. Slot numbers are stored on
/// each layer, so a slot's position in <see cref="SceneLayoutDescriptor.SlotNames"/> is fixed once
/// shipped. The player draws each layout as a CSS grid with these slots in this order.
/// </summary>
public static class SceneLayouts
{
    public static IReadOnlyList<SceneLayoutDescriptor> All { get; } =
    [
        new(SceneLayout.Full, "Full screen", "One thing filling the whole screen.", ["Main"]),
        new(SceneLayout.SplitLeftRight, "Split", "Two halves side by side.", ["Left", "Right"]),
        new(SceneLayout.LowerThird, "Lower third", "A big main area with a strip along the bottom.", ["Main", "Bottom strip"]),
        new(SceneLayout.LShape, "L-shape", "A main area with a side panel and a strip along the bottom.", ["Main", "Side panel", "Bottom strip"]),
        new(SceneLayout.PictureInPicture, "Picture in picture", "A main area with a small inset in the corner.", ["Main", "Inset"]),
        new(SceneLayout.Grid2x2, "Grid", "Four equal quarters.", ["Top left", "Top right", "Bottom left", "Bottom right"]),
    ];

    public static SceneLayoutDescriptor Get(SceneLayout layout) =>
        All.FirstOrDefault(d => d.Layout == layout) ?? All[0];

    public static int SlotCount(SceneLayout layout) => Get(layout).SlotCount;

    /// <summary>The player's name for a layout (its CSS class is show-layout-{name}).</summary>
    public static string CssName(SceneLayout layout) => layout switch
    {
        SceneLayout.SplitLeftRight => "split",
        SceneLayout.LowerThird => "lower-third",
        SceneLayout.LShape => "l-shape",
        SceneLayout.PictureInPicture => "pip",
        SceneLayout.Grid2x2 => "grid",
        _ => "full",
    };

    public static bool IsValidSlot(SceneLayout layout, int slot) => slot >= 0 && slot < SlotCount(layout);
}
