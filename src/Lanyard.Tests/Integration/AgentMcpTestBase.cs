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

// Runs the real app and talks to its MCP server with the SDK's own client. Each area of tools has
// its own test class on top of this.
public abstract class AgentMcpTestBase
{
    protected const string Password = "Agent-Mcp-Pw1!";
    protected const int Ipswich = ApplicationDbContext.SeedIpswichLocationId;
    protected const int Wisbech = ApplicationDbContext.SeedWisbechLocationId;

    protected CustomWebApplicationFactory _factory = null!;

    [TestInitialize]
    public async Task SetupFactory()
    {
        _factory = CreateFactory();
        _factory.CreateClient();
        await SetPartiesAsync(Ipswich, true);
    }

    // For an area that needs something swapped out, such as the speech engine.
    protected virtual CustomWebApplicationFactory CreateFactory() => new();

    [TestCleanup]
    public void CleanupFactory() => _factory.Dispose();

    protected async Task WithDbAsync(Func<ApplicationDbContext, UserManager<UserProfile>, Task> action)
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>());
    }

    protected Task SetPartiesAsync(int locationId, bool enabled) => SetFeatureAsync(CompanyFeature.Parties, locationId, enabled);

    protected Task SetFeatureAsync(CompanyFeature feature, int locationId, bool enabled) => WithDbAsync(async (ctx, _) =>
    {
        LocationFeatureSetting? setting = await ctx.LocationFeatureSettings.FirstOrDefaultAsync(x => x.LocationId == locationId && x.Feature == feature);

        if (setting is null)
        {
            setting = new LocationFeatureSetting { LocationId = locationId, Feature = feature };
            ctx.LocationFeatureSettings.Add(setting);
        }

        setting.IsEnabled = enabled;
        await ctx.SaveChangesAsync();
    });

    protected async Task<string> AddUserAsync(string userName, params string[] roles)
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
    protected async Task<IssuedAgentAccessKey> MakeKeyAsync(string userId, bool readOnly = false)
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

    protected async Task<McpClient> ConnectAsync(string token)
    {
        HttpClient http = _factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http, ownsHttpClient: true));
    }

    protected async Task<HttpStatusCode> StatusAsync(string? token, string path = "/mcp")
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

    protected static async Task<JsonElement> CallAsync(McpClient client, string tool, object? args = null)
    {
        CallToolResult result = await CallRawAsync(client, tool, args);
        Assert.AreNotEqual(true, result.IsError, Text(result));

        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    protected static async Task<CallToolResult> CallRawAsync(McpClient client, string tool, object? args = null) =>
        await client.CallToolAsync(tool, args is null ? null : JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(x => x.Name, x => (object?)x.Value));

    protected static string Text(CallToolResult result) => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(x => x.Text));

    // A refusal can come back as an error result or a protocol error, depending on where it's caught.
    protected static async Task<string> RefusalAsync(McpClient client, string tool, object? args = null)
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
}
