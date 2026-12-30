using System.Net.Http;
using Lanyard.Application.Services.Branding;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Which of the phone app's sign-in screens an address opens on: the companies, or the sign-in of the
// one this phone last used. Change company is in the address (/login?choose=1), so a reload stays on
// the list, and a link to a company that has gone says so.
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

    private async Task<string> GetAsync(string path, bool inApp = true, int? lastCompany = null)
    {
        using HttpResponseMessage response = await SendAsync(path, inApp, lastCompany, followRedirects: true);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync();
    }

    private async Task<HttpResponseMessage> SendAsync(string path, bool inApp, int? lastCompany, bool followRedirects)
    {
        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = followRedirects });

        if (inApp)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", IPhoneApp);
        }

        if (lastCompany is not null)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"{AppInstallLinks.CompanyCookieName}={lastCompany}");
        }

        return await client.GetAsync(path);
    }

    [TestMethod]
    public async Task Login_FirstOpen_ListsTheCompanies()
    {
        string html = await GetAsync("/login");

        StringAssert.Contains(html, "Choose your company");
        Assert.IsFalse(html.Contains("Change company", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Login_AfterACompanyWasUsed_OpensOnItsSignInForm()
    {
        string html = await GetAsync("/login", lastCompany: 1);

        StringAssert.Contains(html, "action=\"/api/auth/login-form\"");
        StringAssert.Contains(html, "Change company");
    }

    [TestMethod]
    public async Task Login_AfterACompanyWasUsed_KeepsWhereTheyWereGoing_AndWhatWentWrong()
    {
        using HttpResponseMessage response = await SendAsync("/login?returnUrl=%2Frota&error=Signed%20out", inApp: true, lastCompany: 1, followRedirects: false);

        string? location = response.Headers.Location?.OriginalString;
        Assert.IsNotNull(location);
        StringAssert.Contains(location, "company=1");
        StringAssert.Contains(location, "returnUrl=%2Frota");
        StringAssert.Contains(location, "error=Signed%20out");
    }

    [TestMethod]
    [DataRow("/login?choose=1", 1, DisplayName = "Change company")]
    [DataRow("/login", 424242, DisplayName = "The last company has gone")]
    public async Task Login_AfterACompanyWasUsed_StillListsTheCompanies(string path, int lastCompany)
    {
        string html = await GetAsync(path, lastCompany: lastCompany);

        StringAssert.Contains(html, "Choose your company");
        Assert.IsFalse(html.Contains(CompanyGone, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Login_InABrowser_IsNotSentOnToTheLastCompany()
    {
        using HttpResponseMessage response = await SendAsync("/login", inApp: false, lastCompany: 1, followRedirects: false);

        Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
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
