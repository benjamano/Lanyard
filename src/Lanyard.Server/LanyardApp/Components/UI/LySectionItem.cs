using Microsoft.FluentUI.AspNetCore.Components;

namespace Lanyard.App.Components.UI;

public sealed record LySectionItem(string Id, string Label, Icon? Icon = null, bool Done = false, bool Locked = false);
