using System.Diagnostics;
using OpenTelemetry;

namespace Lanyard.App.Services.Telemetry;

/// <summary>
/// Stops database spans that have no parent from being exported. Background services (the automation
/// engine, imports, alert checks) query the database every few seconds outside any request, and each of
/// those queries would otherwise arrive as its own one-span trace. Queries made while handling a request,
/// hub call or Blazor event keep their parent and are exported as normal.
/// Must be added before the exporter: the export processor skips activities that are not recorded.
/// </summary>
public sealed class DropRootDatabaseSpansProcessor : BaseProcessor<Activity>
{
    public const string NpgsqlSourceName = "Npgsql";

    public override void OnEnd(Activity data)
    {
        if (IsRootDatabaseSpan(data))
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }

    public static bool IsRootDatabaseSpan(Activity activity) =>
        activity.Source.Name == NpgsqlSourceName && activity.Parent is null && activity.ParentSpanId == default;
}
