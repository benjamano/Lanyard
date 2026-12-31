using System.Reflection;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Lanyard.Tests.Integration;

/// <summary>
/// Lets a disposed test server leave memory. Hundreds of tests start one each, at about 20 MB, so keeping them
/// would take gigabytes. ASP.NET Core's rate limiting middleware starts a timer that it never disposes, which holds
/// its server for good. The app only ever has one, so that only matters here. Nothing public reaches the limiter,
/// so this follows the request pipeline to it.
/// </summary>
internal sealed class TestServerRelease(IServer server) : IHostedLifecycleService, IDisposable
{
    // .NET leaves old objects alone while the machine has memory to spare, so without a nudge they pile up anyway.
    // This frees servers disposed earlier: the one being disposed is still in use, and the latest have handlers left.
    private const int CollectEvery = 10;

    private static int _disposed;

    private readonly List<IDisposable> _limiters = [];

    // The pipeline exists once everything has started.
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (server is TestServer)
        {
            _limiters.AddRange(FindLimiters());

            if (_limiters.Count == 0)
            {
                throw new InvalidOperationException("Couldn't find the rate limiter in the request pipeline, so every test's server would stay in memory. ASP.NET Core's private names have probably changed.");
            }
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _limiters.ForEach(x => x.Dispose());

        if (Interlocked.Increment(ref _disposed) % CollectEvery == 0)
        {
            GC.Collect();
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IEnumerable<IDisposable> FindLimiters()
    {
        // TestServer's application, then the hosting layer's, then the first piece of middleware.
        object? hosting = Field(Field(server, "_application"), "_application");
        Queue<object> waiting = new();
        HashSet<object> seen = new(ReferenceEqualityComparer.Instance);
        Add(Field(hosting, "_application"));

        while (waiting.TryDequeue(out object? step))
        {
            if (step.GetType().Name == "RateLimitingMiddleware")
            {
                return Fields(step).Select(x => x.Value).OfType<PartitionedRateLimiter<HttpContext>>().ToList();
            }

            // Middleware holds the next step as a RequestDelegate. A lambda also holds the middleware it calls.
            bool isLambda = step.GetType().Name.Contains('<');

            foreach ((_, object? value) in Fields(step))
            {
                if (value is RequestDelegate || (isLambda && value is not null and not Delegate and not IServiceProvider and not string))
                {
                    Add(value);
                }
            }
        }

        return [];

        void Add(object? value)
        {
            if ((value is Delegate step ? step.Target : value) is object target && seen.Add(target))
            {
                waiting.Enqueue(target);
            }
        }
    }

    private static object? Field(object? owner, string name) => owner is null ? null : Fields(owner).FirstOrDefault(x => x.Name == name).Value;

    private static IEnumerable<(string Name, object? Value)> Fields(object owner)
    {
        for (Type? type = owner.GetType(); type is not null; type = type.BaseType)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                yield return (field.Name, field.GetValue(owner));
            }
        }
    }
}
