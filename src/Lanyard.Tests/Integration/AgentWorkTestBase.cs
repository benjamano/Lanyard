using System.Text.Json;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

// Shared by the tests of the checklist, training, automation, chat and file tools.
public abstract class AgentWorkTestBase : AgentMcpTestBase
{
    protected async Task<(string UserId, McpClient Client)> SignInAsync(string userName, params string[] roles)
    {
        string userId = await AddUserAsync(userName, [.. roles, AgentAccess.CanUseAiAgents]);

        return (userId, await ConnectAsync((await MakeKeyAsync(userId)).Token));
    }

    protected Task TurnOnAsync(CompanyFeature feature) => SetFeatureAsync(feature, Ipswich, true);

    protected async Task<(int CompanyId, int LocationId)> AddOtherCompanyAsync()
    {
        Company company = new() { Name = "Somewhere Else" };
        Location location = new() { Name = "Elsewhere", CompanyId = 0, Company = company };

        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Locations.Add(location);
            await ctx.SaveChangesAsync();
        });

        return (company.Id, location.Id);
    }

    protected static async Task AssertNoToolsAsync(McpClient client, params string[] names)
    {
        string[] offered = [.. (await client.ListToolsAsync()).Select(x => x.Name).Intersect(names)];
        Assert.AreEqual(0, offered.Length, string.Join(", ", offered));
    }

    protected static Guid Id(JsonElement from, string name = "id") => from.GetProperty(name).GetGuid();

    protected static JsonElement[] Items(JsonElement from, string name) => [.. from.GetProperty(name).EnumerateArray()];
}
