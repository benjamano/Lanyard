using System.Diagnostics;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Lanyard.App.Services.Telemetry;

/// <summary>
/// Gives every Blazor interaction (a click, a JS-to-.NET call, a render acknowledgement) its own trace.
/// Blazor runs that work on the circuit, not inside the SignalR hub call that delivered it, so without
/// this the database queries behind a click attach to the tab's WebSocket request span, which is only
/// exported when the tab closes.
/// The span ends when Blazor has dispatched the interaction, not when an async event handler finishes:
/// work after the handler's first await still nests under it but can run past its end, so read a slow
/// click's time from its child spans rather than the root span's duration.
/// </summary>
public sealed class BlazorInteractionTracingCircuitHandler : CircuitHandler
{
    public const string ActivitySourceName = "Lanyard.Blazor";
    public const string ActivityName = "Blazor interaction";

    private static readonly ActivitySource Source = new(ActivitySourceName);

    // The interaction span of the work running in this async flow. Blazor starts its own event span as a
    // new root, so TraceNoiseFilterProcessor uses this to fold that span's name into the interaction.
    private static readonly AsyncLocal<Activity?> CurrentInteraction = new();

    public static Activity? Current => CurrentInteraction.Value;

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(
        Func<CircuitInboundActivityContext, Task> next) => context => RunTracedAsync(context, next);

    private static async Task RunTracedAsync(
        CircuitInboundActivityContext context, Func<CircuitInboundActivityContext, Task> next)
    {
        if (!Source.HasListeners())
        {
            await next(context);
            return;
        }

        // Start a new trace rather than nesting under the WebSocket request span. The change to
        // Activity.Current stays inside this async method and is undone when it returns.
        Activity.Current = null;
        using Activity? activity = Source.StartActivity(ActivityName, ActivityKind.Server);
        activity?.SetTag("aspnetcore.components.circuit.id", context.Circuit.Id);
        CurrentInteraction.Value = activity;

        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("error.type", ex.GetType().FullName);
            throw;
        }
    }
}
