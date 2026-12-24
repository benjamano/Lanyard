using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Which of the phone app's sign-in screens an address opens on. "Choosing" lives in the address
// (/login?choose=1), so a reload stays on the list, and a link to a company that has gone says so.
[TestClass]
public class AppSignInIntegrationTests
{
    private const string IPhoneApp = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) Mobile/15E148 LanyardApp";
    private const string CompanyGone = "That company is no longer on Lanyard.";

    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup() => _factory = new CustomWebApplicationFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task<string> GetAsync(string path, bool inApp = true)
    {
        HttpClient client = _factory.CreateClient();

        if (inApp)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", IPhoneApp);
        }

        return await client.GetStringAsync(path);
    }

    [TestMethod]
    public async Task Login_OpensOnTheOpeningScreen()
    {
        string html = await GetAsync("/login");

        StringAssert.Contains(html, "app-welcome-hero");
        Assert.IsFalse(html.Contains("Choose your company", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Login_Choose_OpensOnTheCompanies()
    {
        string html = await GetAsync("/login?choose=1");

        StringAssert.Contains(html, "Choose your company");
        Assert.IsFalse(html.Contains(CompanyGone, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Login_WithACompanyThatHasGone_ListsTheCompanies_AndSaysSo(bool inApp)
    {
        string html = await GetAsync("/login?company=424242", inApp);

        StringAssert.Contains(html, CompanyGone);
        StringAssert.Contains(html, "Choose your company");
    }

    [TestMethod]
    public async Task Login_WithACompany_OpensOnItsSignInForm_WhateverChooseSays()
    {
        string html = await GetAsync("/login?company=1&choose=1");

        StringAssert.Contains(html, "action=\"/api/auth/login-form\"");
        StringAssert.Contains(html, "Change company");
        Assert.IsFalse(html.Contains("Choose your company", StringComparison.Ordinal));
    }
}
