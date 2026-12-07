using System.Diagnostics;
using OpenTelemetry;

namespace Lanyard.App.Services.Telemetry;

/// <summary>
/// Shapes what is exported so that each request, kiosk hub call and Blazor interaction reads as one trace,
/// and drops spans that only add noise. Must be added before the exporter: the export processor skips
/// activities that are not recorded.
/// <list type="bullet">
/// <item>Database spans with no parent are dropped. Background services (the automation engine, imports,
/// alert checks) query the database every few seconds outside any request, and each of those queries
/// would otherwise arrive as its own one-span trace.</item>
/// <item>Blazor's own ComponentHub calls (OnRenderCompleted, EndInvokeJSFromDotNet and so on) are dropped.
/// They fire about once a second per open tab, take microseconds, only hand work to the circuit, and
/// hang off the tab's WebSocket request span. Other hubs (the kiosk hub) are kept: their database work
/// runs inside the hub call.</item>
/// <item>Blazor's event span ("Event onclick -> Component.Method") is a separate root of its own. When it
/// starts inside a <see cref="BlazorInteractionTracingCircuitHandler"/> interaction, the interaction takes
/// its name and the event span is dropped, so a click shows as one trace with its queries under it.</item>
/// <item>Interactions that did nothing worth seeing (no user event and no child spans, e.g. render
/// acknowledgements and JS interop replies) are dropped. Navigations are traced by Blazor's own
/// "Route ..." span, which is kept.</item>
/// </list>
/// </summary>
public sealed class TraceNoiseFilterProcessor : BaseProcessor<Activity>
{
    public const string NpgsqlSourceName = "Npgsql";
    public const string SignalRServerSourceName = "Microsoft.AspNetCore.SignalR.Server";
    public const string ComponentsSourceName = "Microsoft.AspNetCore.Components";
    private const string ComponentHubPrefix = "Microsoft.AspNetCore.Components.Server.ComponentHub/";
    private const string BlazorEventPrefix = "Event ";
    private const string KeepProperty = "lanyard.keep";
    private const string FoldedProperty = "lanyard.folded";

    public override void OnStart(Activity data)
    {
        if (data.Parent is { } parent && IsInteraction(parent))
        {
            parent.SetCustomProperty(KeepProperty, true);
        }

        if (IsBlazorEvent(data) && BlazorInteractionTracingCircuitHandler.Current is { } interaction)
        {
            interaction.DisplayName = data.DisplayName;
            interaction.SetCustomProperty(KeepProperty, true);
            data.SetCustomProperty(FoldedProperty, true);
        }
    }

    public override void OnEnd(Activity data)
    {
        if (IsNoise(data))
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }

    public static bool IsNoise(Activity activity) =>
        IsRootDatabaseSpan(activity)
        || IsComponentHubCall(activity)
        || activity.GetCustomProperty(FoldedProperty) is true
        || (IsInteraction(activity) && activity.GetCustomProperty(KeepProperty) is not true);

    private static bool IsInteraction(Activity activity) =>
        activity.Source.Name == BlazorInteractionTracingCircuitHandler.ActivitySourceName;

    private static bool IsBlazorEvent(Activity activity) =>
        activity.Source.Name == ComponentsSourceName
        && activity.DisplayName.StartsWith(BlazorEventPrefix, StringComparison.Ordinal);

    private static bool IsRootDatabaseSpan(Activity activity) =>
        activity.Source.Name == NpgsqlSourceName && activity.Parent is null && activity.ParentSpanId == default;

    private static bool IsComponentHubCall(Activity activity) =>
        activity.Source.Name == SignalRServerSourceName
        && activity.DisplayName.StartsWith(ComponentHubPrefix, StringComparison.Ordinal);
}
