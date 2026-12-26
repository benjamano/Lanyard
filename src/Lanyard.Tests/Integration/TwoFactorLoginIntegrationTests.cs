using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Integration;

// Covers the routing/redirect glue a service-level test can't see: PasswordSignInAsync returning
// RequiresTwoFactor must divert the real login-form POST to /login/verify-2fa instead of signing
// the user in, and the protected app must stay unreachable until the code is verified. There's no
// HTTP endpoint for enabling 2FA (it's UI-only via ISecurityService), so these tests flip
// TwoFactorEnabled directly through UserManager as an arrange step and drive only the login/verify
// flow itself over HTTP.
[TestClass]
public class TwoFactorLoginIntegrationTests
{
    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _factory = new CustomWebApplicationFactory();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    private async Task<UserProfile> EnableEmailTwoFactorForSeedAdminAsync()
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile admin = await userManager.FindByNameAsync("admin")
            ?? throw new InvalidOperationException("Seed admin user not found.");

        await userManager.SetTwoFactorEnabledAsync(admin, true);
        return admin;
    }

    private async Task<string> GenerateEmailCodeAsync()
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile admin = await userManager.FindByNameAsync("admin")
            ?? throw new InvalidOperationException("Seed admin user not found.");

        return await userManager.GenerateTwoFactorTokenAsync(admin, TokenOptions.DefaultEmailProvider);
    }

    [TestMethod]
    public async Task Login_WithTwoFactorEnabledUser_RedirectsToVerifyPage_NotSignedIn()
    {
        await EnableEmailTwoFactorForSeedAdminAsync();

        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        HttpResponseMessage loginResponse = await client.PostAsync("/api/auth/login-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = "admin",
                ["password"] = CustomWebApplicationFactory.SeedAdminPassword
            }));

        Assert.IsTrue((int)loginResponse.StatusCode is >= 300 and < 400, $"Expected a redirect, got {(int)loginResponse.StatusCode}.");
        Assert.IsNotNull(loginResponse.Headers.Location);
        StringAssert.StartsWith(loginResponse.Headers.Location!.OriginalString, "/login/verify-2fa");

        HttpResponseMessage pageResponse = await client.GetAsync("/manage/dashboards");
        Assert.IsTrue((int)pageResponse.StatusCode is >= 300 and < 400, "The account should not be signed in until the 2FA code is verified.");
    }

    [TestMethod]
    public async Task VerifyTwoFactorForm_WrongCode_DoesNotSignIn()
    {
        await EnableEmailTwoFactorForSeedAdminAsync();

        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await client.PostAsync("/api/auth/login-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = "admin",
                ["password"] = CustomWebApplicationFactory.SeedAdminPassword,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
            }));

        HttpResponseMessage verifyResponse = await client.PostAsync("/api/auth/verify-2fa-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["code"] = "000000",
                ["provider"] = TokenOptions.DefaultEmailProvider,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
            }));

        Assert.IsTrue((int)verifyResponse.StatusCode is >= 300 and < 400);

        HttpResponseMessage pageResponse = await client.GetAsync("/manage/dashboards");
        Assert.IsTrue((int)pageResponse.StatusCode is >= 300 and < 400, "A wrong 2FA code must not sign the account in.");
    }

    [TestMethod]
    public async Task VerifyTwoFactorForm_RightCode_CompletesSignIn()
    {
        await EnableEmailTwoFactorForSeedAdminAsync();

        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await client.PostAsync("/api/auth/login-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = "admin",
                ["password"] = CustomWebApplicationFactory.SeedAdminPassword,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
            }));

        string code = await GenerateEmailCodeAsync();

        HttpResponseMessage verifyResponse = await client.PostAsync("/api/auth/verify-2fa-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["code"] = code,
                ["provider"] = TokenOptions.DefaultEmailProvider,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
            }));

        Assert.IsTrue((int)verifyResponse.StatusCode is >= 300 and < 400);

        HttpResponseMessage pageResponse = await client.GetAsync("/manage/dashboards");
        Assert.AreEqual(HttpStatusCode.OK, pageResponse.StatusCode);
    }

    private static FormUrlEncodedContent LoginForm() => new(new Dictionary<string, string>
    {
        ["username"] = "admin",
        ["password"] = CustomWebApplicationFactory.SeedAdminPassword,
        ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
    });

    private static FormUrlEncodedContent CodeForm(string code) => new(new Dictionary<string, string>
    {
        ["code"] = code,
        ["provider"] = TokenOptions.DefaultEmailProvider,
        ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString()
    });

    // Security Issue 9.11: lockout was only consulted to word the error after a wrong code, so a
    // locked-out account could still sign in with a correct one.
    [TestMethod]
    public async Task VerifyTwoFactorForm_LockedOutAccount_RightCodeDoesNotSignIn()
    {
        UserProfile admin = await EnableEmailTwoFactorForSeedAdminAsync();
        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await client.PostAsync("/api/auth/login-form", LoginForm());

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
            await userManager.SetLockoutEndDateAsync((await userManager.FindByIdAsync(admin.Id))!, DateTimeOffset.UtcNow.AddMinutes(15));
        }

        HttpResponseMessage verifyResponse = await client.PostAsync("/api/auth/verify-2fa-form", CodeForm(await GenerateEmailCodeAsync()));

        StringAssert.Contains(verifyResponse.Headers.Location!.OriginalString, "locked");
        HttpResponseMessage pageResponse = await client.GetAsync("/manage/dashboards");
        Assert.IsTrue((int)pageResponse.StatusCode is >= 300 and < 400, "A locked-out account must not sign in, even with the right code.");
    }

    // Re-entering the right password between code guesses must not wipe the failed-code count.
    [TestMethod]
    public async Task VerifyTwoFactorForm_WrongCodes_LockTheAccountEvenIfThePasswordIsReentered()
    {
        UserProfile admin = await EnableEmailTwoFactorForSeedAdminAsync();
        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        for (int attempt = 0; attempt < 5; attempt++)
        {
            await client.PostAsync("/api/auth/login-form", LoginForm());
            await client.PostAsync("/api/auth/verify-2fa-form", CodeForm("000000"));
        }

        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        Assert.IsTrue(await userManager.IsLockedOutAsync((await userManager.FindByIdAsync(admin.Id))!));
    }

    // Security Issue 9.14 (login CSRF): another site posting the sign-in form would sign the
    // victim in to the attacker's account.
    [TestMethod]
    public async Task LoginForm_PostedFromAnotherSite_IsRefused()
    {
        HttpClient client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using HttpRequestMessage crossSite = new(HttpMethod.Post, "/api/auth/login-form") { Content = LoginForm() };
        crossSite.Headers.Add("Origin", "https://evil.example");
        HttpResponseMessage refused = await client.SendAsync(crossSite);

        StringAssert.StartsWith(refused.Headers.Location!.OriginalString, "/login?error=");
        Assert.IsTrue((int)(await client.GetAsync("/manage/dashboards")).StatusCode is >= 300 and < 400, "A cross-site sign-in must not sign anyone in.");

        using HttpRequestMessage sameSite = new(HttpMethod.Post, "/api/auth/login-form") { Content = LoginForm() };
        sameSite.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        HttpResponseMessage accepted = await client.SendAsync(sameSite);

        Assert.AreEqual("/", accepted.Headers.Location!.OriginalString);
    }

    // The phone app draws its own version of the step, under the company's band. It must post the same
    // fields to the same endpoint as the browser's page, which the sign-in test above covers.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task VerifyPage_InTheApp_IsUnderTheCompanysBand_AndPostsTheSameFields(bool inApp)
    {
        await EnableEmailTwoFactorForSeedAdminAsync();

        HttpClient client = _factory.CreateClient();

        if (inApp)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppUserAgent);
        }

        HttpResponseMessage response = await client.PostAsync("/api/auth/login-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = "admin",
                ["password"] = CustomWebApplicationFactory.SeedAdminPassword,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString(),
                ["company"] = "1"
            }));

        string html = await response.Content.ReadAsStringAsync();

        StringAssert.Contains(html, "Verify your identity");
        StringAssert.Contains(html, "action=\"/api/auth/verify-2fa-form\"");
        StringAssert.Contains(html, "name=\"provider\"");
        StringAssert.Contains(html, "name=\"code\"");
        StringAssert.Contains(html, "name=\"rememberMachine\"");
        Assert.AreEqual(inApp, html.Contains("Back to sign in", StringComparison.Ordinal));
        Assert.AreEqual(inApp, html.Contains("app-band-name", StringComparison.Ordinal));
    }

    private const string AppUserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) Mobile/15E148 LanyardApp";

    // Signed in as far as the code, on an account with both an authenticator app and emailed codes.
    private async Task<HttpClient> CreateClientAtTheCodeStepAsync(bool inApp)
    {
        UserProfile admin = await EnableEmailTwoFactorForSeedAdminAsync();

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            UserManager<UserProfile> userManager = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
            await userManager.ResetAuthenticatorKeyAsync((await userManager.FindByIdAsync(admin.Id))!);
        }

        HttpClient client = _factory.CreateClient();

        if (inApp)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", AppUserAgent);
        }

        await client.PostAsync("/api/auth/login-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = "admin",
                ["password"] = CustomWebApplicationFactory.SeedAdminPassword,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString(),
                ["company"] = "1"
            }));

        return client;
    }

    private static string CodeFormProvider(string html) =>
        System.Text.RegularExpressions.Regex.Match(html, "name=\"provider\" value=\"([^\"]*)\"").Groups[1].Value;

    // Otherwise the page came back on the authenticator app, and the right emailed code typed next
    // was checked as an authenticator code and refused.
    [TestMethod]
    [DataRow("Authenticator", true)]
    [DataRow("Email", true)]
    [DataRow("RecoveryCode", true)]
    [DataRow("Authenticator", false)]
    [DataRow("Email", false)]
    [DataRow("RecoveryCode", false)]
    public async Task WrongCode_ComesBackToTheSameKindOfCode_WithTheSameMessage(string provider, bool inApp)
    {
        HttpClient client = await CreateClientAtTheCodeStepAsync(inApp);

        HttpResponseMessage response = await client.PostAsync("/api/auth/verify-2fa-form", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["code"] = "000000",
                ["provider"] = provider,
                ["locationId"] = ApplicationDbContext.SeedIpswichLocationId.ToString(),
                ["company"] = "1"
            }));

        string html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(provider, CodeFormProvider(html));
        StringAssert.Contains(html, "Invalid or expired code.");
    }

    [TestMethod]
    public async Task VerifyPage_WithAKindOfCodeItDoesNotKnow_IgnoresIt()
    {
        HttpClient client = await CreateClientAtTheCodeStepAsync(inApp: true);

        string html = await client.GetStringAsync("/login/verify-2fa?locationId=1&company=1&way=zz-made-up");

        Assert.AreEqual("Authenticator", CodeFormProvider(html));
        Assert.IsFalse(html.Contains("zz-made-up", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("", true)]
    [DataRow("&way=RecoveryCode", false)]
    [DataRow("&way=Authenticator", false)]
    public async Task VerifyPage_SaysTheCodeWasSent_OnlyWhereItIsTyped(string way, bool shown)
    {
        foreach (bool inApp in new[] { true, false })
        {
            HttpClient client = await CreateClientAtTheCodeStepAsync(inApp);

            string html = await client.GetStringAsync($"/login/verify-2fa?locationId=1&company=1&sent=true{way}");

            Assert.AreEqual(shown, html.Contains("A code has been sent to your email.", StringComparison.Ordinal), $"In the app: {inApp}");
        }
    }

    // The sign-in page reads the request to know it's in the app, so going back has to be a request:
    // target="_top" is what keeps Blazor's router from handling the link in the page.
    [TestMethod]
    public async Task VerifyPage_InTheApp_GoesBackWithAFullPageLoad()
    {
        HttpClient client = await CreateClientAtTheCodeStepAsync(inApp: true);

        string html = await client.GetStringAsync("/login/verify-2fa?locationId=1&company=1");

        StringAssert.Matches(html, new System.Text.RegularExpressions.Regex("<a [^>]*class=\"app-back\"[^>]*target=\"_top\""));
    }

    [TestMethod]
    public async Task VerifyPage_InTheApp_IsInTheChosenLocationsBranding()
    {
        HttpClient client = await CreateClientAtTheCodeStepAsync(inApp: true);

        string withCompany = await client.GetStringAsync($"/login/verify-2fa?locationId={ApplicationDbContext.SeedIpswichLocationId}&company=1");
        string withoutCompany = await client.GetStringAsync($"/login/verify-2fa?locationId={ApplicationDbContext.SeedIpswichLocationId}");

        static string Band(string html) => System.Text.RegularExpressions.Regex.Match(html, "app-band-name[^>]*>([^<]*)<").Groups[1].Value;

        Assert.AreNotEqual("Sign in", Band(withCompany));
        Assert.AreEqual(Band(withCompany), Band(withoutCompany));
    }
}
