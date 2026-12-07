using System.Diagnostics;
using Lanyard.App.Services.Telemetry;

namespace Lanyard.Tests.Services.Telemetry;

[TestClass]
public class DropRootDatabaseSpansProcessorTests
{
    private const string RequestSourceName = "Lanyard.Tests.Telemetry.Request";

    private static ActivityListener ListenToAll() => new()
    {
        ShouldListenTo = source => source.Name is DropRootDatabaseSpansProcessor.NpgsqlSourceName or RequestSourceName,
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
        using ActivitySource npgsql = new(DropRootDatabaseSpansProcessor.NpgsqlSourceName);
        using Activity query = StartRoot(npgsql, "lanyard");

        new DropRootDatabaseSpansProcessor().OnEnd(query);

        Assert.IsFalse(query.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenDatabaseSpanHasParent_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource requests = new(RequestSourceName);
        using ActivitySource npgsql = new(DropRootDatabaseSpansProcessor.NpgsqlSourceName);
        using Activity request = StartRoot(requests, "GET /rota");
        using Activity query = npgsql.StartActivity("lanyard", ActivityKind.Client)!;

        new DropRootDatabaseSpansProcessor().OnEnd(query);

        Assert.IsTrue(query.Recorded);
    }

    [TestMethod]
    public void OnEnd_WhenRootSpanIsNotDatabase_ThenItStaysRecorded()
    {
        using ActivityListener listener = ListenToAll();
        ActivitySource.AddActivityListener(listener);
        using ActivitySource requests = new(RequestSourceName);
        using Activity call = StartRoot(requests, "GET");

        new DropRootDatabaseSpansProcessor().OnEnd(call);

        Assert.IsTrue(call.Recorded);
    }
}
