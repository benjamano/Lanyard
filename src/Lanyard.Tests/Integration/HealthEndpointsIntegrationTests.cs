using System.Net;
using Lanyard.Application.Services.ErrorAlerts;
using Lanyard.Application.Services.Health;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Integration;

[TestClass]
public class HealthEndpointsIntegrationTests
{
    private static readonly string[] AllowedHeaders = ["Cache-Control", "Content-Type", "Content-Length", "X-Robots-Tag"];

    private static WebApplicationFactory<Program> With(CustomWebApplicationFactory factory, bool healthy, bool started)
    {
        Mock<ISiteHealthService> health = new();
        health.Setup(x => x.IsHealthyAsync()).ReturnsAsync(healthy);
        health.Setup(x => x.HasStartedAsync()).ReturnsAsync(started);

        return factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISiteHealthService>();
            services.AddSingleton(health.Object);
        }));
    }

    [TestMethod]
    [DataRow("/health", true, false, HttpStatusCode.OK, "ok")]
    [DataRow("/health", false, true, HttpStatusCode.ServiceUnavailable, "not ok")]
    [DataRow("/health/started", false, true, HttpStatusCode.OK, "ok")]
    [DataRow("/health/started", true, false, HttpStatusCode.ServiceUnavailable, "not ok")]
    public async Task SaysOkOrNotOk_SignedOut_AndNothingElse(string path, bool healthy, bool started, HttpStatusCode status, string body)
    {
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = With(factory, healthy, started);
        HttpClient client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        HttpResponseMessage response = await client.GetAsync(path);

        Assert.AreEqual(status, response.StatusCode);
        Assert.AreEqual(body, await response.Content.ReadAsStringAsync());
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);

        // Also proves it's answered before the rest of the pipeline, which adds the site's own
        // headers after redirecting to HTTPS. Railway and some monitors ask over plain HTTP.
        string[] extra = [.. response.Headers.Concat(response.Content.Headers).Select(x => x.Key).Except(AllowedHeaders)];
        Assert.IsEmpty(extra, string.Join(", ", extra));
    }

    // Uptime monitors often ask for the headers only.
    [TestMethod]
    public async Task HeadRequests_GetTheSameStatus()
    {
        using CustomWebApplicationFactory factory = new();
        using WebApplicationFactory<Program> app = With(factory, healthy: false, started: true);
        HttpClient client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health/started"))).StatusCode);
    }

    [TestMethod]
    public async Task ABrandNewInstall_IsOk_UntilARealCompanyIsRequired()
    {
        using CustomWebApplicationFactory factory = new();
        Assert.AreEqual(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health")).StatusCode);

        using CustomWebApplicationFactory strictFactory = new();
        using WebApplicationFactory<Program> strict = strictFactory.WithWebHostBuilder(x => x.UseSetting("Health:RequireRealCompany", "true"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await strict.CreateClient().GetAsync("/health")).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await strict.CreateClient().GetAsync("/health/started")).StatusCode);
    }

    // Without this, the count would silently stay at nought.
    [TestMethod]
    public void AnErrorLoggedAnywhereInTheApp_IsCounted()
    {
        using CustomWebApplicationFactory factory = new();
        ErrorTally tally = factory.Services.GetRequiredService<ErrorTally>();
        int before = tally.Read().Count;

        factory.Services.GetRequiredService<ILogger<HealthEndpointsIntegrationTests>>().LogError("broken");

        // Not exactly one more: the app's background jobs may log errors of their own.
        Assert.IsGreaterThan(before, tally.Read().Count);
    }
}
