namespace Lanyard.App.Components.Manager.Training;

/// <summary>What the Training dashboard's sections share in the new look, where one toolbar serves them all:
/// a section puts its own picker into it, and the course stays chosen from one section to the next. The classic
/// look has no such toolbar, so there a section gets none of this.</summary>
public sealed class TrainingDashboardView
{
    /// <summary>Where in the toolbar a section's picker goes.</summary>
    public static readonly object PickerSlot = new();

    public Guid CourseId { get; set; }
    public string PersonId { get; set; } = string.Empty;

    /// <summary>What the toolbar's Bulk assign does, set by the section that can.</summary>
    public Func<Task>? BulkAssign { get; set; }
}
