using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Android and Apple fetch these files with no cookies and no redirects allowed, so they must come
// straight back from the real pipeline: no login redirect, the right content type.
[TestClass]
public class MobileAppLinksIntegrationTests
{
    private sealed class ConfiguredFactory : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("MobileApp:AppleTeamId", "ABCDE12345");
            builder.UseSetting("MobileApp:AndroidCertFingerprints:0", "AA:BB:CC");
        }
    }

    [TestMethod]
    public async Task WellKnownFiles_AreServedAnonymously_AsJson()
    {
        using ConfiguredFactory factory = new();
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (string path in new[] { "/.well-known/assetlinks.json", "/.well-known/apple-app-site-association" })
        {
            HttpResponseMessage response = await client.GetAsync(path);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
            Assert.AreEqual("application/json", response.Content.Headers.ContentType?.MediaType, path);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "uk.co.benjaminmercer.lanyard", path);
        }
    }

    [TestMethod]
    public async Task WellKnownFiles_NotConfigured_AreNotFound_NotALoginRedirect()
    {
        using CustomWebApplicationFactory factory = new();
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        HttpResponseMessage response = await client.GetAsync("/.well-known/assetlinks.json");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
