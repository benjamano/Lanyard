using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Shared.Projection.Shows;

namespace Lanyard.App.Components.Kiosk.Show;

/// <summary>Scene text with its live-data tokens filled in, as screens show it.</summary>
public static class SceneText
{
    /// <summary>
    /// <paramref name="text"/> with each token swapped for its live value, its own fallback, or
    /// the data source's default fallback, in that order.
    /// </summary>
    public static string Render(string? text, IReadOnlyDictionary<string, string>? values) =>
        ShowTokens.Render(
            text,
            key => values is not null && values.TryGetValue(key, out string? value) ? value : null,
            key => ProjectionBindingCatalogue.Find(key)?.DefaultFallback);

    public static string SizeClass(SceneTextSize size) => size switch
    {
        SceneTextSize.Small => "show-text-small",
        SceneTextSize.Medium => "show-text-medium",
        SceneTextSize.Large => "show-text-large",
        SceneTextSize.Huge => "show-text-huge",
        _ => "show-text-auto",
    };

    public static string AlignClass(SceneTextAlign align) => align switch
    {
        SceneTextAlign.Left => "show-align-left",
        SceneTextAlign.Right => "show-align-right",
        _ => "show-align-centre",
    };
}
