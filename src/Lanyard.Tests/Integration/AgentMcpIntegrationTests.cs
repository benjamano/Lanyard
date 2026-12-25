using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Tests.Integration;

// The MCP server end to end, with the SDK's own client. A caller with nobody signed in sees every
// company, so what matters most is that a key always acts as its owner and never as nobody.
[TestClass]
public class AgentMcpIntegrationTests
{
    private const string Password = "Agent-Mcp-Pw1!";
    private const int Ipswich = ApplicationDbContext.SeedIpswichLocationId;
    private const int Wisbech = ApplicationDbContext.SeedWisbechLocationId;

    private CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _factory = new CustomWebApplicationFactory();
        _factory.CreateClient();
        await SetPartiesAsync(Ipswich, true);
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private async Task WithDbAsync(Func<ApplicationDbContext, UserManager<UserProfile>, Task> action)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>());
    }

    private Task SetPartiesAsync(int locationId, bool enabled) => WithDbAsync(async (ctx, _) =>
    {
        LocationFeatureSetting? setting = await ctx.LocationFeatureSettings.FirstOrDefaultAsync(x => x.LocationId == locationId && x.Feature == CompanyFeature.Parties);

        if (setting is null)
        {
            setting = new LocationFeatureSetting { LocationId = locationId, Feature = CompanyFeature.Parties };
            ctx.LocationFeatureSettings.Add(setting);
        }

        setting.IsEnabled = enabled;
        await ctx.SaveChangesAsync();
    });

    private async Task<string> AddUserAsync(string userName, params string[] roles)
    {
        string id = string.Empty;

        await WithDbAsync(async (ctx, users) =>
        {
            UserProfile user = new() { UserName = userName, Email = $"{userName}@example.com", FirstName = userName, LastName = "Test", EmailConfirmed = true };
            Assert.IsTrue((await users.CreateAsync(user, Password)).Succeeded);

            foreach (string role in roles)
            {
                Assert.IsTrue((await users.AddToRoleAsync(user, role)).Succeeded, role);
            }

            ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = user.Id, LocationId = Ipswich });
            await ctx.SaveChangesAsync();
            id = user.Id;
        });

        return id;
    }

    // Makes the key as the signed-in person would, from their own session at Ipswich.
    private async Task<IssuedAgentAccessKey> MakeKeyAsync(string userId, bool readOnly = false)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        UserManager<UserProfile> users = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile user = (await users.FindByIdAsync(userId))!;
        ClaimsPrincipal principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<UserProfile>>().CreateAsync(user);
        ((ClaimsIdentity)principal.Identity!).AddClaims([new(LocationClaimTypes.LocationId, $"{Ipswich}"), new(LocationClaimTypes.CompanyId, $"{ApplicationDbContext.SeedPlay2DayCompanyId}")]);
        ((IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));

        var issued = await scope.ServiceProvider.GetRequiredService<IAgentAccessKeyService>().CreateMyKeyAsync("Test agent", readOnly, 30);
        Assert.IsTrue(issued.IsSuccess, issued.Error);

        return issued.Data!;
    }

    private async Task<McpClient> ConnectAsync(string token)
    {
        HttpClient http = _factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http, ownsHttpClient: true));
    }

    private async Task<HttpStatusCode> StatusAsync(string? token, string path = "/mcp")
    {
        HttpClient http = _factory.CreateClient(new() { AllowAutoRedirect = false });

        if (token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");

        return path == "/mcp"
            ? (await http.PostAsJsonAsync(path, new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } })).StatusCode
            : (await http.GetAsync(path)).StatusCode;
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, object? args = null)
    {
        CallToolResult result = await CallRawAsync(client, tool, args);
        Assert.AreNotEqual(true, result.IsError, Text(result));

        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static async Task<CallToolResult> CallRawAsync(McpClient client, string tool, object? args = null) =>
        await client.CallToolAsync(tool, args is null ? null : JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(x => x.Name, x => (object?)x.Value));

    private static string Text(CallToolResult result) => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(x => x.Text));

    // A refusal can come back as an error result or a protocol error, depending on where it's caught.
    private static async Task<string> RefusalAsync(McpClient client, string tool, object? args = null)
    {
        try
        {
            CallToolResult result = await CallRawAsync(client, tool, args);
            Assert.AreEqual(true, result.IsError, $"{tool} wasn't refused.");
            return Text(result);
        }
        catch (ModelContextProtocol.McpException ex)
        {
            return ex.Message;
        }
    }

    private static object NewParty(int? locationId = null) => new
    {
        date = "2027-07-10", startTime = "14:00", endTime = "16:00", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890",
        children = 12, eatTime = "15:00", partyType = "Play", totalPrice = 200m, depositAmount = 50m, notes = "Bring candles", locationId
    };

    [TestMethod]
    public async Task Manager_AddsChangesPaysAndCancelsAParty()
    {
        string userId = await AddUserAsync("agentmanager", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId)).Token);

        JsonElement me = await CallAsync(client, "lanyard_whoami");
        Assert.AreEqual("agentmanager", me.GetProperty("userName").GetString());
        Assert.AreEqual(Ipswich, me.GetProperty("currentLocationId").GetInt32());

        JsonElement added = await CallAsync(client, "lanyard_parties_add", NewParty());
        Guid id = added.GetProperty("id").GetGuid();

        await WithDbAsync(async (ctx, _) =>
        {
            PartyBooking stored = await ctx.PartyBookings.SingleAsync(x => x.Id == id);
            Assert.AreEqual(userId, stored.CreateByUserId, "The booking is recorded against the key's owner.");
            Assert.AreEqual(ApplicationDbContext.SeedPlay2DayCompanyId, stored.CompanyId);
            Assert.AreEqual(new DateTime(2027, 7, 10, 13, 0, 0, DateTimeKind.Utc), stored.StartUtc, "14:00 in British Summer Time.");
        });

        // Into winter: the times stay as typed, and what isn't passed isn't touched.
        JsonElement moved = await CallAsync(client, "lanyard_parties_update", new { partyId = id, date = "2027-11-20", notes = "", children = 15 });
        Assert.AreEqual("2027-11-20", moved.GetProperty("date").GetString());
        Assert.AreEqual("14:00", moved.GetProperty("startTime").GetString());
        Assert.AreEqual("15:00", moved.GetProperty("eatTime").GetString());
        Assert.AreEqual(15, moved.GetProperty("children").GetInt32());
        Assert.AreEqual("Ava", moved.GetProperty("childName").GetString());
        Assert.IsTrue(!moved.TryGetProperty("notes", out JsonElement notes) || notes.ValueKind == JsonValueKind.Null);

        foreach (string status in new[] { "PaidInFull", "DepositPaid", "Unpaid" })
        {
            JsonElement paid = await CallAsync(client, "lanyard_parties_set_payment", new { partyId = id, status });
            Assert.AreEqual(status, paid.GetProperty("payment").GetString());
        }

        await CallAsync(client, "lanyard_parties_set_cancelled", new { partyId = id, cancelled = true });
        JsonElement day = await CallAsync(client, "lanyard_parties_list", new { from = "2027-11-20" });
        Assert.AreEqual(0, day.GetProperty("parties").GetArrayLength());
    }

    // An imported party can finish after midnight. Changing something else, or the date, keeps that.
    [TestMethod]
    public async Task PartyPastMidnight_KeepsItsTimesWhenChanged()
    {
        string userId = await AddUserAsync("agentlate", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId)).Token);
        Guid id = (await CallAsync(client, "lanyard_parties_add", NewParty())).GetProperty("id").GetGuid();

        await WithDbAsync(async (ctx, _) =>
        {
            PartyBooking stored = await ctx.PartyBookings.SingleAsync(x => x.Id == id);
            (stored.StartUtc, stored.EndUtc, stored.EatTimeUtc) = (new(2027, 7, 10, 21, 30, 0, DateTimeKind.Utc), new(2027, 7, 10, 23, 30, 0, DateTimeKind.Utc), null);
            await ctx.SaveChangesAsync();
        });

        await CallAsync(client, "lanyard_parties_update", new { partyId = id, notes = "Late one" });
        await CallAsync(client, "lanyard_parties_update", new { partyId = id, date = "2027-07-17" });

        await WithDbAsync(async (ctx, _) =>
        {
            PartyBooking stored = await ctx.PartyBookings.SingleAsync(x => x.Id == id);
            Assert.AreEqual(new DateTime(2027, 7, 17, 21, 30, 0, DateTimeKind.Utc), stored.StartUtc);
            Assert.AreEqual(new DateTime(2027, 7, 17, 23, 30, 0, DateTimeKind.Utc), stored.EndUtc);
        });
    }

    [TestMethod]
    public async Task Update_CanChangeTheHireKindAndClearNumbers_AndRepeatingACancelSavesNothing()
    {
        string userId = await AddUserAsync("agenteditor", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId)).Token);
        Guid id = (await CallAsync(client, "lanyard_parties_add", NewParty())).GetProperty("id").GetGuid();

        await CallAsync(client, "lanyard_parties_update", new { partyId = id, privateHireKind = "LaserTagOnly", clear = new[] { "totalPrice", "depositAmount" } });
        await WithDbAsync(async (ctx, _) =>
        {
            PartyBooking stored = await ctx.PartyBookings.SingleAsync(x => x.Id == id);
            Assert.AreEqual(PrivateHireKind.LaserTagOnly, stored.HireKind);
            Assert.IsNull(stored.TotalPrice);
            Assert.IsNull(stored.DepositAmount);
        });

        async Task<DateTime?> CancelAsync()
        {
            JsonElement party = await CallAsync(client, "lanyard_parties_set_cancelled", new { partyId = id, cancelled = true });
            Assert.AreEqual("Cancelled", party.GetProperty("status").GetString());
            DateTime? changed = null;
            await WithDbAsync(async (ctx, _) => changed = (await ctx.PartyBookings.SingleAsync(x => x.Id == id)).UpdateDate);

            return changed;
        }

        Assert.AreEqual(await CancelAsync(), await CancelAsync());
    }

    [TestMethod]
    public async Task PageRoles_DecideWhichToolsExist()
    {
        string userId = await AddUserAsync("agentstaff", "Staff", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId)).Token);

        IList<McpClientTool> tools = await client.ListToolsAsync();
        CollectionAssert.AreEqual(new[] { "lanyard_whoami" }, tools.Select(x => x.Name).ToArray());
        await RefusalAsync(client, "lanyard_parties_list", new { from = "2027-07-10" });
    }

    [TestMethod]
    public async Task ReadOnlyKey_CanLookButNotChange()
    {
        string userId = await AddUserAsync("agentreader", "Manager", AgentAccess.CanUseAiAgents);
        await using McpClient client = await ConnectAsync((await MakeKeyAsync(userId, readOnly: true)).Token);

        IList<McpClientTool> tools = await client.ListToolsAsync();
        Assert.IsTrue(tools.Any(x => x.Name == "lanyard_parties_list"));
        Assert.IsFalse(tools.Any(x => x.Name == "lanyard_parties_add"));

        StringAssert.Contains(await RefusalAsync(client, "lanyard_parties_add", NewParty()), "read only");
        await WithDbAsync(async (ctx, _) => Assert.IsFalse(await ctx.PartyBookings.AnyAsync(x => x.ChildName == "Ava")));
    }

    [TestMethod]
    public async Task FeatureSwitchedOff_HidesAndRefusesItsTools()
    {
        string userId = await AddUserAsync("agentnofeature", "Manager", AgentAccess.CanUseAiAgents);
        string token = (await MakeKeyAsync(userId)).Token;
        await SetPartiesAsync(Ipswich, false);
        await using McpClient client = await ConnectAsync(token);

        Assert.IsFalse((await client.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_parties")));
        StringAssert.Contains(await RefusalAsync(client, "lanyard_parties_list", new { from = "2027-07-10" }), "switched on");
    }

    [TestMethod]
    public async Task OtherLocationsAndCompanies_AreOutOfReach()
    {
        Guid otherCompanyParty = Guid.NewGuid();
        int otherLocationId = 0;

        await WithDbAsync(async (ctx, _) =>
        {
            Company company = new() { Name = "Somewhere Else" };
            ctx.Companies.Add(company);
            await ctx.SaveChangesAsync();
            Location location = new() { Name = "Elsewhere", CompanyId = company.Id };
            ctx.Locations.Add(location);
            await ctx.SaveChangesAsync();
            otherLocationId = location.Id;
            ctx.PartyBookings.Add(new PartyBooking { Id = otherCompanyParty, CompanyId = company.Id, LocationId = location.Id, ChildName = "Secret", ContactName = "x", ContactPhone = "1", StartUtc = new(2027, 7, 10, 10, 0, 0, DateTimeKind.Utc), EndUtc = new(2027, 7, 10, 12, 0, 0, DateTimeKind.Utc) });
            await ctx.SaveChangesAsync();
        });

        await using McpClient manager = await ConnectAsync((await MakeKeyAsync(await AddUserAsync("agentlocal", "Manager", AgentAccess.CanUseAiAgents))).Token);
        await RefusalAsync(manager, "lanyard_parties_list", new { from = "2027-07-10", locationId = Wisbech });

        // An Admin's scope passes every location check in the services, so this is the harder case.
        await using McpClient admin = await ConnectAsync((await MakeKeyAsync(await AddUserAsync("agentadmin", "Admin"))).Token);
        await CallAsync(admin, "lanyard_parties_list", new { from = "2027-07-10", locationId = Wisbech });
        await RefusalAsync(admin, "lanyard_parties_list", new { from = "2027-07-10", locationId = otherLocationId });
        await RefusalAsync(admin, "lanyard_parties_add", NewParty(otherLocationId));
        StringAssert.Contains(await RefusalAsync(admin, "lanyard_parties_get", new { partyId = otherCompanyParty }), "not found");
    }

    [TestMethod]
    [DataRow("revoke")]
    [DataRow("password")]
    [DataRow("role")]
    [DataRow("location")]
    [DataRow("lockout")]
    [DataRow("expiry")]
    public async Task Key_StopsWorkingStraightAway(string change)
    {
        string userId = await AddUserAsync("agentleaver", "Manager", AgentAccess.CanUseAiAgents);
        IssuedAgentAccessKey key = await MakeKeyAsync(userId);
        Assert.AreEqual(HttpStatusCode.OK, await StatusAsync(key.Token));

        await WithDbAsync(async (ctx, users) =>
        {
            UserProfile user = (await users.FindByIdAsync(userId))!;
            AgentAccessKey row = await ctx.AgentAccessKeys.SingleAsync(x => x.Id == key.Id);

            switch (change)
            {
                case "revoke": row.IsActive = false; break;
                case "expiry": row.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1); break;
                case "location": ctx.UserLocationMemberships.RemoveRange(ctx.UserLocationMemberships.Where(x => x.UserId == userId)); break;
                case "password": Assert.IsTrue((await users.ChangePasswordAsync(user, Password, Password + "2")).Succeeded); break;
                case "role": Assert.IsTrue((await users.RemoveFromRoleAsync(user, AgentAccess.CanUseAiAgents)).Succeeded); break;
                case "lockout": Assert.IsTrue((await users.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1))).Succeeded); break;
            }

            await ctx.SaveChangesAsync();
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(key.Token));
    }

    [TestMethod]
    public async Task OnlyAKey_OpensTheEndpoint_AndAKeyOpensNothingElse()
    {
        string token = (await MakeKeyAsync(await AddUserAsync("agentonly", "Admin"))).Token;

        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync(token + "x"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await StatusAsync("nonsense"));

        // Admin's page, with an Admin's key: sent to sign in like anyone else.
        Assert.AreEqual(HttpStatusCode.Redirect, await StatusAsync(token, "/automation/new"));
    }

    // Clients try a GET for a stream the server doesn't offer, and read the bare 405.
    [TestMethod]
    public async Task OtherErrors_AreBareStatusCodes()
    {
        HttpResponseMessage response = await _factory.CreateClient(new() { AllowAutoRedirect = false }).GetAsync("/mcp");

        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.AreEqual(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task WithoutThePermission_NoKeyCanBeMade()
    {
        string userId = await AddUserAsync("agentnotallowed", "Manager");

        AssertFailedException refused = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => MakeKeyAsync(userId));
        StringAssert.Contains(refused.Message, "isn't allowed to use AI agents");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AccountPage_OffersKeysOnlyToPeopleWhoMayHaveOne(bool allowed)
    {
        await AddUserAsync("agentaccount", allowed ? ["Staff", AgentAccess.CanUseAiAgents] : ["Staff"]);
        HttpClient client = _factory.CreateClient();
        HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login", new { username = "agentaccount", password = Password, locationId = Ipswich });
        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);

        string page = await client.GetStringAsync("/account/manage");

        StringAssert.Contains(page, "Delete your account");
        Assert.AreEqual(allowed, page.Contains("id=\"ai-agents\""));
        Assert.AreEqual(allowed, page.Contains("No keys yet"));
    }

    [TestMethod]
    public void RoleName_ReadsAsWords() => Assert.AreEqual("Can use AI agents", Lanyard.App.Components.Manager.RoleDisplayNames.For(AgentAccess.CanUseAiAgents));

    // A tool with no [Authorize] would be open to every key holder without anyone deciding that.
    [TestMethod]
    public void EveryTool_SaysWhoMayUseItAndWhetherItChangesAnything()
    {
        McpServerTool[] tools = [.. _factory.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!];
        Assert.IsTrue(tools.Length > 1);

        foreach (McpServerTool tool in tools)
        {
            Assert.IsTrue(tool.Metadata.OfType<IAuthorizeData>().Any(), $"{tool.ProtocolTool.Name} needs [Authorize].");
            StringAssert.StartsWith(tool.ProtocolTool.Name, "lanyard_");
            Assert.IsNotNull(tool.ProtocolTool.Annotations?.ReadOnlyHint ?? tool.ProtocolTool.Annotations?.DestructiveHint, $"{tool.ProtocolTool.Name} must set ReadOnly or Destructive.");
        }
    }
}
