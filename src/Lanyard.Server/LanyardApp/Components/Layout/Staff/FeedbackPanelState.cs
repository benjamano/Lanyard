namespace Lanyard.App.Components.Layout.Staff;

// Lets something other than the header's Feedback button open the feedback panel. In the iPhone and
// Android app the header button is hidden and the panel opens from the menu's "Send feedback" instead.
// One per circuit.
public sealed class FeedbackPanelState
{
    public event Action? OpenRequested;

    public void Open() => OpenRequested?.Invoke();
}
