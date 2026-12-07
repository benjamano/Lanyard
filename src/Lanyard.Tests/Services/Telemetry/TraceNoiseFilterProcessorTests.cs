using System.Diagnostics;
using Lanyard.App.Services.Telemetry;

namespace Lanyard.Tests.Services.Telemetry;

[TestClass]
public class TraceNoiseFilterProcessorTests
{
    private const string RequestSourceName = "Lanyard.Tests.Telemetry.Request";

    private static ActivityListener ListenToAll() => new()
    {
        ShouldListenTo = source => source.Name is TraceNoiseFilterProcessor.NpgsqlSourceName or TraceNoiseFilterProcessor.SignalRServerSourceName
            or TraceNoiseFilterProcessor.ComponentsSourceName or BlazorInteractionTracingCircuitHandler.ActivitySourceName or RequestSourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };

    private static Activity StartRoot(ActivitySource source, string name)
    {
        Activity.Current = null;
        return source.StartActivity(name, ActivityKind.Client)!;
    }

    [TestMethod]
    public void OnEnd_WhenDatabaseSpanHasNoParent_ThenItIsNotRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource npgsql = new(TraceNoiseFilterProcessor.NpgsqlSourceName);
        using Activity query = StartRoot(npgsql, "lanyard");

        new TraceNoiseFilterProcessor().OnEnd(query);

        Assert.IsFalse(query.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenDatabaseSpanHasParent_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource requests = new(RequestSourceName);
        using ActivitySource npgsql = new(TraceNoiseFilterProcessor.NpgsqlSourceName);
        using Activity request = StartRoot(requests, "GET /rota");
        using Activity query = npgsql.StartActivity("lanyard", ActivityKind.Client)!;

        new TraceNoiseFilterProcessor().OnEnd(query);

        Assert.IsTrue(query.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenRootSpanIsNotDatabase_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource requests = new(RequestSourceName);
        using Activity call = StartRoot(requests, "GET");

        new TraceNoiseFilterProcessor().OnEnd(call);

        Assert.IsTrue(call.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenSpanIsBlazorComponentHubCall_ThenItIsNotRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource signalR = new(TraceNoiseFilterProcessor.SignalRServerSourceName);
        using Activity call = StartRoot(signalR, "Microsoft.AspNetCore.Components.Server.ComponentHub/OnRenderCompleted");

        new TraceNoiseFilterProcessor().OnEnd(call);

        Assert.IsFalse(call.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenSpanIsKioskHubCall_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource signalR = new(TraceNoiseFilterProcessor.SignalRServerSourceName);
        using Activity call = StartRoot(signalR, "Lanyard.Application.SignalR.SignalRControlHub/ReportKioskHealth");

        new TraceNoiseFilterProcessor().OnEnd(call);

        Assert.IsTrue(call.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenInteractionHadNoChildren_ThenItIsNotRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource blazor = new(BlazorInteractionTracingCircuitHandler.ActivitySourceName);
        TraceNoiseFilterProcessor processor = new();
        using Activity interaction = StartRoot(blazor, BlazorInteractionTracingCircuitHandler.ActivityName);
        processor.OnStart(interaction);

        processor.OnEnd(interaction);

        Assert.IsFalse(interaction.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenInteractionRanADatabaseQuery_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource blazor = new(BlazorInteractionTracingCircuitHandler.ActivitySourceName);
        using ActivitySource npgsql = new(TraceNoiseFilterProcessor.NpgsqlSourceName);
        TraceNoiseFilterProcessor processor = new();
        using Activity interaction = StartRoot(blazor, BlazorInteractionTracingCircuitHandler.ActivityName);
        using (Activity query = npgsql.StartActivity("lanyard", ActivityKind.Client)!)
        {
            processor.OnStart(query);
            processor.OnEnd(query);
            Assert.IsTrue(query.Recorded);
        }

        processor.OnEnd(interaction);

        Assert.IsTrue(interaction.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenSpanIsComponentsRouteSpan_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource components = new(TraceNoiseFilterProcessor.ComponentsSourceName);
        TraceNoiseFilterProcessor processor = new();
        using Activity route = StartRoot(components, "Route /rota -> Rota");
        processor.OnStart(route);

        processor.OnEnd(route);

        Assert.IsTrue(route.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenSpanStartsUnderAnInteractionThatEndedEmpty_ThenItIsNotRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource blazor = new(BlazorInteractionTracingCircuitHandler.ActivitySourceName);
        using ActivitySource npgsql = new(TraceNoiseFilterProcessor.NpgsqlSourceName);
        TraceNoiseFilterProcessor processor = new();
        Activity interaction = StartRoot(blazor, BlazorInteractionTracingCircuitHandler.ActivityName);
        processor.OnStart(interaction);
        interaction.SetEndTime(interaction.StartTimeUtc.AddMilliseconds(5));
        processor.OnEnd(interaction);
        Activity.Current = interaction;

        using Activity lateQuery = npgsql.StartActivity("lanyard", ActivityKind.Client)!;
        processor.OnStart(lateQuery);
        processor.OnEnd(lateQuery);

        Assert.IsFalse(lateQuery.Recorded);
        Activity.Current = null;
        interaction.Dispose();
    }
}
