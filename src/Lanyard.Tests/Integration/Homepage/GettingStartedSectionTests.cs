using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration.Homepage;

[TestClass]
public class GettingStartedSectionTests
{
    [TestMethod]
    public async Task Homepage_ShowsTheThreeStepsToGetStarted()
    {
        using CustomWebApplicationFactory factory = new();
        HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        // The classic homepage: the new look has its own, shorter page (PublicHomepageIntegrationTests).
        client.DefaultRequestHeaders.Add("Cookie", $"{Lanyard.App.Components.Layout.UiPreference.CookieName}={Lanyard.App.Components.Layout.UiPreference.ClassicValue}");
        string html = await client.GetStringAsync("/");

        StringAssert.Contains(html, "How to get started");
        StringAssert.Contains(html, "We set up your company");
        StringAssert.Contains(html, "Install the venue app");
    }
}
