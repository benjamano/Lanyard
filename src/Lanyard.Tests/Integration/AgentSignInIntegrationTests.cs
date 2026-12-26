using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

// Connecting an AI app by signing in with Lanyard: the SDK's own client against the real app and its
// real page, then everything that must not work.
[TestClass]
public partial class AgentSignInIntegrationTests : AgentMcpTestBase
{
    private const string AppAddress = "https://app.example/oauth/client.json";
    private const string AppReturn = "https://app.example/callback";
    private const string Verifier = "a-code-verifier-that-is-at-least-43-characters-long";
    private const string Origin = "http://localhost";

    private static readonly string Challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    [GeneratedRegex("<input[^>]*type=\"hidden\"[^>]*name=\"([^\"]+)\"[^>]*value=\"([^\"]*)\"")]
    private static partial Regex HiddenField();

    // An app Lanyard has already looked up; AgentClientResolverTests covers the looking up.
    private void KnowApp() => _factory.Services.GetRequiredService<IMemoryCache>()
        .Set($"agent-client:{AppAddress}", new AgentClientInfo("Test app", [AppReturn, "http://127.0.0.1/callback"], null));

    private async Task<HttpClient> SignInAsync(string userName, params string[] roles)
    {
        await AddUserAsync(userName, roles);
        HttpClient browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        HttpResponseMessage login = await browser.PostAsJsonAsync("/api/auth/login", new { username = userName, password = Password, locationId = Ipswich });
        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);

        return browser;
    }

    private static Dictionary<string, string?> Request() => new()
    {
        ["response_type"] = "code",
        ["client_id"] = AppAddress,
        ["redirect_uri"] = AppReturn,
        ["code_challenge"] = Challenge,
        ["code_challenge_method"] = "S256",
        ["state"] = "a b&c",
        ["resource"] = $"{Origin}/mcp"
    };

    private static async Task<(string Page, Dictionary<string, string> Fields)> OpenAsync(HttpClient browser, string address)
    {
        HttpResponseMessage response = await browser.GetAsync(address);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        string page = await response.Content.ReadAsStringAsync();

        return (page, HiddenField().Matches(page).ToDictionary(x => WebUtility.HtmlDecode(x.Groups[1].Value), x => WebUtility.HtmlDecode(x.Groups[2].Value)));
    }

    // Opens the page as a browser would, chooses, and gives back where it was sent.
    private static async Task<Uri> DecideAsync(HttpClient browser, string address, string decision = "connect", string access = "write")
    {
        (string _, Dictionary<string, string> fields) = await OpenAsync(browser, address);
        fields["decision"] = decision;
        fields["access"] = access;
        HttpResponseMessage response = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);

        return response.Headers.Location!;
    }

    private static string Address(Dictionary<string, string?> request) => QueryHelpers.AddQueryString("/oauth/authorize", request);

    private static async Task<string> CodeAsync(HttpClient browser, string access = "write") =>
        QueryHelpers.ParseQuery((await DecideAsync(browser, Address(Request()), access: access)).Query)["code"].ToString();

    private async Task<(HttpStatusCode Status, JsonElement Body)> TokenAsync(Dictionary<string, string> fields)
    {
        HttpResponseMessage response = await _factory.CreateClient().PostAsync("/oauth/token", new FormUrlEncodedContent(fields));

        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static Dictionary<string, string> Exchange(string code) => new()
    {
        ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = AppAddress, ["redirect_uri"] = AppReturn, ["code_verifier"] = Verifier
    };

    private static Dictionary<string, string> Refresh(string token) => new() { ["grant_type"] = "refresh_token", ["refresh_token"] = token, ["client_id"] = AppAddress };

    private async Task<(string Access, string Refresh)> ConnectAppAsync(HttpClient browser, string access = "write")
    {
        (HttpStatusCode status, JsonElement body) = await TokenAsync(Exchange(await CodeAsync(browser, access)));
        Assert.AreEqual(HttpStatusCode.OK, status, body.ToString());

        return (body.GetProperty("access_token").GetString()!, body.GetProperty("refresh_token").GetString()!);
    }

    private static void AssertRefused((HttpStatusCode Status, JsonElement Body) answer, string error)
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, answer.Status);
        Assert.AreEqual(error, answer.Body.GetProperty("error").GetString());
    }

    // Everything from the address alone: finding out where to sign in, registering, the page, the
    // tokens, and a tool call as that person.
    [TestMethod]
    public async Task SdkClient_SignsInFromTheAddressAlone_AndWorksAsThatPerson()
    {
        using HttpClient browser = await SignInAsync("signinmanager", "Manager", AgentAccess.CanUseAiAgents);
        HttpClient http = _factory.CreateClient();

        await using McpClient client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            OAuth = new ClientOAuthOptions
            {
                RedirectUri = new Uri("http://localhost:5999/callback"),
                DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "SDK client" },
                AuthorizationCallbackHandler = async (context, _) =>
                {
                    Dictionary<string, StringValues> answer = QueryHelpers.ParseQuery((await DecideAsync(browser, context.AuthorizationUri.PathAndQuery)).Query);

                    return new AuthorizationResult { Code = answer["code"], Iss = answer["iss"], State = answer["state"] };
                }
            }
        }, http, ownsHttpClient: true));

        Assert.AreEqual("signinmanager", (await CallAsync(client, "lanyard_whoami")).GetProperty("userName").GetString());
        Assert.IsTrue((await client.ListToolsAsync()).Any(x => x.Name == "lanyard_parties_add"));

        string account = await browser.GetStringAsync("/account/manage");
        StringAssert.Contains(account, "Connected apps");
        StringAssert.Contains(account, "SDK client");
    }

    [TestMethod]
    public async Task Page_ShowsWhoIsAskingAndWhere_AndCantBeFramed()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinpage", "Admin");
        HttpResponseMessage response = await browser.GetAsync(Address(Request()));
        string page = await response.Content.ReadAsStringAsync();

        foreach (string expected in new[] { "Connect Test app?", "app.example", "signinpage Test", "Play2Day Ipswich", "Read only", "Can make changes" })
        {
            StringAssert.Contains(page, expected);
        }

        StringAssert.Matches(page, new Regex("value=\"read\"[^>]*checked"));
        Assert.IsFalse(Regex.IsMatch(page, "value=\"write\"[^>]*checked"));
        Assert.AreEqual("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        StringAssert.Contains(string.Join(";", response.Headers.GetValues("Content-Security-Policy")), "frame-ancestors 'none'");
    }

    [TestMethod]
    public async Task ReadOnly_IsWhatHappensUnlessTheOtherWasChosen()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinreader", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await ConnectAppAsync(browser, access: "")).Access);

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name == "lanyard_parties_add"));
        StringAssert.Contains(await RefusalAsync(client, "lanyard_parties_set_cancelled", new { partyId = Guid.NewGuid(), cancelled = true }), "read only");

        // An app that only asked to read can't be given more, whatever the form says.
        Dictionary<string, string?> request = Request();
        request["scope"] = "read";
        string code = QueryHelpers.ParseQuery((await DecideAsync(browser, Address(request))).Query)["code"].ToString();
        Assert.AreEqual("read", (await TokenAsync(Exchange(code))).Body.GetProperty("scope").GetString());
    }

    [TestMethod]
    public async Task Cancel_TellsTheAppAndConnectsNothing()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signincancel", "Admin");
        Uri sentTo = await DecideAsync(browser, Address(Request()), decision: "cancel");

        Assert.AreEqual(AppReturn, sentTo.GetLeftPart(UriPartial.Path));
        Dictionary<string, StringValues> answer = QueryHelpers.ParseQuery(sentTo.Query);
        Assert.AreEqual("access_denied", answer["error"].ToString());
        Assert.AreEqual("a b&c", answer["state"].ToString());
        Assert.AreEqual(Origin, answer["iss"].ToString());
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.AgentAccessKeys.AnyAsync()));
    }

    // Nothing about these can be trusted, so the person stays here and the app hears nothing.
    [TestMethod]
    [DataRow("redirect_uri", "https://evil.example/callback")]
    [DataRow("redirect_uri", "https://app.example/callback/")]
    [DataRow("redirect_uri", "https://app.example/callback?x=1")]
    [DataRow("redirect_uri", "https://app.example.evil.example/callback")]
    [DataRow("redirect_uri", "http://app.example/callback")]
    [DataRow("redirect_uri", null)]
    [DataRow("client_id", "00000000000000000000000000000001")]
    [DataRow("client_id", "http://app.example/client.json")]
    [DataRow("client_id", null)]
    [DataRow("code_challenge", null)]
    [DataRow("code_challenge", "short")]
    [DataRow("code_challenge_method", "plain")]
    [DataRow("code_challenge_method", null)]
    [DataRow("response_type", "token")]
    [DataRow("resource", "https://other.example/mcp")]
    public async Task BadRequest_StaysOnThePage(string field, string? value)
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinbad", "Admin");
        (string _, Dictionary<string, string> fields) = await OpenAsync(browser, Address(Request()));
        Dictionary<string, string?> request = Request();
        request[field] = value;

        (string page, Dictionary<string, string> _) = await OpenAsync(browser, Address(request.Where(x => x.Value is not null).ToDictionary()));
        StringAssert.Contains(page, "connect this app");
        Assert.IsFalse(page.Contains("/oauth/consent"));

        // Nor by changing the form of a good one.
        fields.Remove(field);

        if (value is not null)
        {
            fields[field] = value;
        }

        fields["decision"] = "connect";
        HttpResponseMessage posted = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.Redirect, posted.StatusCode);
        StringAssert.StartsWith(posted.Headers.Location!.OriginalString, "/oauth/authorize?");
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.AgentAccessKeys.AnyAsync()));
    }

    [TestMethod]
    public async Task Consent_NeedsThePagesOwnForm_AndSomeoneAllowed()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinforged", "Admin");
        Dictionary<string, string?> forged = Request();
        forged["decision"] = "connect";
        Assert.AreEqual(HttpStatusCode.BadRequest, (await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(forged))).StatusCode);

        // Signed out: sent to sign in, and back here afterwards.
        HttpResponseMessage signedOut = await _factory.CreateClient(new() { AllowAutoRedirect = false }).GetAsync(Address(Request()));
        Assert.AreEqual(HttpStatusCode.Redirect, signedOut.StatusCode);
        StringAssert.Contains(Uri.UnescapeDataString(signedOut.Headers.Location!.OriginalString), "/oauth/authorize?");

        // Without the role there's no page and no form.
        using HttpClient staff = await SignInAsync("signinstaff", "Staff");
        HttpResponseMessage refused = await staff.GetAsync(Address(Request()));
        Assert.IsFalse((await refused.Content.ReadAsStringAsync()).Contains("Test app"));

        // A key is not a session.
        string key = (await MakeKeyAsync(await AddUserAsync("signinkey", "Admin"))).Token;
        Assert.AreEqual(HttpStatusCode.Redirect, await StatusAsync(key, Address(Request())));
    }

    [TestMethod]
    [DataRow("code_verifier", "another-verifier-that-is-at-least-43-characters-long")]
    [DataRow("redirect_uri", "http://127.0.0.1/callback")]
    [DataRow("client_id", "https://other.example/client.json")]
    public async Task Code_IsOnlyGoodToTheAppThatAsked(string field, string value)
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinstolen", "Admin");
        Dictionary<string, string> exchange = Exchange(await CodeAsync(browser));
        string good = exchange[field];
        exchange[field] = value;
        AssertRefused(await TokenAsync(exchange), AgentOAuthErrors.InvalidGrant);

        exchange.Remove(field);
        AssertRefused(await TokenAsync(exchange), AgentOAuthErrors.InvalidRequest);

        exchange[field] = good;
        Assert.AreEqual(HttpStatusCode.OK, (await TokenAsync(exchange)).Status);
    }

    [TestMethod]
    public async Task CodeUsedTwice_EndsTheConnection()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signincodetwice", "Admin");
        Dictionary<string, string> exchange = Exchange(await CodeAsync(browser));
        string access = (await TokenAsync(exchange)).Body.GetProperty("access_token").GetString()!;
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(access));

        AssertRefused(await TokenAsync(exchange), AgentOAuthErrors.InvalidGrant);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(access));
    }

    [TestMethod]
    public async Task RefreshToken_WorksOnce_AndASecondUseEndsTheConnection()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinrefresh", "Admin");
        (string _, string first) = await ConnectAppAsync(browser);

        (HttpStatusCode status, JsonElement renewed) = await TokenAsync(Refresh(first));
        Assert.AreEqual(HttpStatusCode.OK, status);
        string access = renewed.GetProperty("access_token").GetString()!;
        string second = renewed.GetProperty("refresh_token").GetString()!;
        Assert.AreNotEqual(first, second);
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(access));

        AssertRefused(await TokenAsync(Refresh(first)), AgentOAuthErrors.InvalidGrant);
        AssertRefused(await TokenAsync(Refresh(second)), AgentOAuthErrors.InvalidGrant);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(access));
    }

    // Each kind of token only does its own job, and none of them opens the rest of Lanyard.
    [TestMethod]
    public async Task Tokens_AreNotInterchangeable()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinmixed", "Admin");
        string code = await CodeAsync(browser);
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(code));
        (string access, string refresh) = await ConnectAppAsync(browser);

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(refresh));
        AssertRefused(await TokenAsync(Refresh(access)), AgentOAuthErrors.InvalidGrant);
        Assert.AreEqual(HttpStatusCode.Redirect, await StatusAsync(access, "/automation/new"));

        Dictionary<string, string> elsewhere = Refresh(refresh);
        elsewhere["resource"] = "https://other.example/mcp";
        AssertRefused(await TokenAsync(elsewhere), AgentOAuthErrors.InvalidTarget);

        // The same database at another address, such as a test site with a copy of it.
        HttpClient other = _factory.CreateClient(new() { BaseAddress = new Uri("http://127.0.0.1") });
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await other.PostAsJsonAsync("/mcp", new { })).StatusCode);
    }

    [TestMethod]
    [DataRow("remove")]
    [DataRow("revoke")]
    [DataRow("password")]
    [DataRow("role")]
    [DataRow("location")]
    [DataRow("lockout")]
    [DataRow("year")]
    public async Task Connection_StopsStraightAway(string change)
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinleaver", "Manager", AgentAccess.CanUseAiAgents);
        (string access, string refresh) = await ConnectAppAsync(browser);
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(access));

        if (change == "revoke")
        {
            HttpResponseMessage revoked = await _factory.CreateClient().PostAsync("/oauth/revoke",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refresh, ["client_id"] = AppAddress }));
            Assert.AreEqual(HttpStatusCode.OK, revoked.StatusCode);
        }

        await WithDbAsync(async (ctx, users) =>
        {
            AgentAccessKey row = await ctx.AgentAccessKeys.SingleAsync();
            Assert.IsTrue(row.ExpiresUtc <= row.CreatedUtc.AddDays(365));
            UserProfile user = (await users.FindByIdAsync(row.UserId))!;

            switch (change)
            {
                case "remove": row.IsActive = false; break;
                case "year": row.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1); break;
                case "location": ctx.UserLocationMemberships.RemoveRange(ctx.UserLocationMemberships.Where(x => x.UserId == user.Id)); break;
                case "password": Assert.IsTrue((await users.ChangePasswordAsync(user, Password, Password + "2")).Succeeded); break;
                case "role": Assert.IsTrue((await users.RemoveFromRoleAsync(user, AgentAccess.CanUseAiAgents)).Succeeded); break;
                case "lockout": Assert.IsTrue((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded); break;
            }

            await ctx.SaveChangesAsync();
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(access));
        AssertRefused(await TokenAsync(Refresh(refresh)), AgentOAuthErrors.InvalidGrant);
    }

    // The company asks everyone for two-factor authentication after this person signed in without it.
    [TestMethod]
    public async Task RequiredTwoFactorNotSetUp_StopsConnectingAndWorking()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signintwofactor", "Admin");
        (string access, string _) = await ConnectAppAsync(browser, access: "read");
        (string _, Dictionary<string, string> fields) = await OpenAsync(browser, Address(Request()));
        await WithDbAsync(async (ctx, _) =>
        {
            (await ctx.Companies.SingleAsync(x => x.Id == ApplicationDbContext.SeedPlay2DayCompanyId)).TwoFactorRequiredSince = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
        });

        // Changing the setting in the app clears its cached answer.
        ((MemoryCache)_factory.Services.GetRequiredService<IMemoryCache>()).Clear();
        KnowApp();

        fields["decision"] = "connect";
        HttpResponseMessage posted = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));
        StringAssert.StartsWith(posted.Headers.Location!.OriginalString, "/oauth/authorize?");
        Assert.IsFalse((await browser.GetStringAsync(posted.Headers.Location.OriginalString)).Contains("/oauth/consent"));

        await using McpClient client = await ConnectAsync(access);
        StringAssert.Contains(await RefusalAsync(client, "lanyard_parties_list", new { }), "two-factor");
    }

    // The session is still open for up to half an hour after the password changes; it can't be used to
    // let an app in.
    [TestMethod]
    public async Task PasswordChangedElsewhere_StopsAnOpenSessionConnectingAnApp()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinstale", "Admin");
        (string _, Dictionary<string, string> fields) = await OpenAsync(browser, Address(Request()));
        await WithDbAsync(async (_, users) =>
            Assert.IsTrue((await users.ChangePasswordAsync((await users.FindByNameAsync("signinstale"))!, Password, Password + "2")).Succeeded));

        fields["decision"] = "connect";
        HttpResponseMessage posted = await browser.PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));

        StringAssert.StartsWith(posted.Headers.Location!.OriginalString, "/oauth/authorize?");
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.AgentAccessKeys.AnyAsync()));
    }

    // Signed out in another tab: they sign in and carry on, rather than starting again from the app.
    [TestMethod]
    public async Task SignedOutBeforeDeciding_ComesBackToTheSameQuestion()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinlate", "Admin");
        (string _, Dictionary<string, string> fields) = await OpenAsync(browser, Address(Request()));
        fields["decision"] = "connect";

        HttpResponseMessage posted = await _factory.CreateClient(new() { AllowAutoRedirect = false }).PostAsync("/oauth/consent", new FormUrlEncodedContent(fields));

        Assert.AreEqual(HttpStatusCode.Redirect, posted.StatusCode);
        StringAssert.StartsWith(posted.Headers.Location!.OriginalString, "/oauth/authorize?");
        Dictionary<string, StringValues> kept = QueryHelpers.ParseQuery(posted.Headers.Location.OriginalString.Split('?')[1]);
        Assert.AreEqual("a b&c", kept["state"].ToString());
        Assert.AreEqual(Challenge, kept["code_challenge"].ToString());
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.AgentAccessKeys.AnyAsync()));
    }

    [TestMethod]
    public async Task Registering_KeepsOnlyAddressesACodeMayGoTo()
    {
        HttpClient app = _factory.CreateClient();

        HttpResponseMessage mixed = await app.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { "cursor://app/callback", AppReturn } });
        Assert.AreEqual(HttpStatusCode.Created, mixed.StatusCode);
        JsonElement registered = await mixed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(AppReturn, registered.GetProperty("redirect_uris").EnumerateArray().Single().GetString());

        foreach (string[] refused in new string[][] { [], ["cursor://app/callback"], ["http://app.example/callback"] })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await app.PostAsJsonAsync("/oauth/register", new { redirect_uris = refused })).StatusCode);
        }
    }

    [TestMethod]
    public async Task OnlyHashesAreStored_AndExpiredTokensAreRefused()
    {
        KnowApp();
        using HttpClient browser = await SignInAsync("signinhashes", "Admin");
        (string access, string refresh) = await ConnectAppAsync(browser);

        await WithDbAsync(async (ctx, _) =>
        {
            List<AgentOAuthToken> rows = await ctx.AgentOAuthTokens.ToListAsync();
            Assert.AreEqual(3, rows.Count);
            Assert.IsTrue(rows.All(x => x.TokenHash.Length == 64 && x.TokenHash != access && x.TokenHash != refresh));
            rows.ForEach(x => x.ExpiresUtc = DateTime.UtcNow.AddSeconds(-1));
            await ctx.SaveChangesAsync();
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(access));
        AssertRefused(await TokenAsync(Refresh(refresh)), AgentOAuthErrors.InvalidGrant);
    }
}
