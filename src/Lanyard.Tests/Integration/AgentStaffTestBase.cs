using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Application.Services.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

// What the rota, people and company tool tests share: people with a key, and a second company
// whose ids must never work.
public abstract class AgentStaffTestBase : AgentMcpTestBase
{
    protected sealed record OtherCompany(int CompanyId, int LocationId, string UserId);

    protected async Task<(string UserId, McpClient Client)> SignInAsync(string userName, params string[] roles)
    {
        string userId = await AddUserAsync(userName, [.. roles, AgentAccess.CanUseAiAgents]);

        return (userId, await ConnectAsync((await MakeKeyAsync(userId)).Token));
    }

    protected Task<(string UserId, McpClient Client)> ManagerAsync() => SignInAsync("agentmanager", "Manager");

    protected Task<(string UserId, McpClient Client)> AdminAsync() => SignInAsync("agentadmin", "Admin");

    protected Task<(string UserId, McpClient Client)> StaffAsync(string userName = "agentstaff") => SignInAsync(userName, "Staff");

    protected async Task<OtherCompany> AddOtherCompanyAsync()
    {
        string userId = await AddUserAsync("outsider", "Staff");
        OtherCompany? other = null;

        await WithDbAsync(async (ctx, _) =>
        {
            Company company = new() { Name = "Other Company", IsActive = true };
            Location location = new() { CompanyId = 0, Company = company, Name = "Elsewhere", IsActive = true };
            ctx.Locations.Add(location);
            await ctx.SaveChangesAsync();
            ctx.UserLocationMemberships.RemoveRange(await ctx.UserLocationMemberships.Where(x => x.UserId == userId).ToListAsync());
            ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = userId, LocationId = location.Id });
            await ctx.SaveChangesAsync();
            other = new OtherCompany(company.Id, location.Id, userId);
        });

        return other!;
    }

    // Someone at the company's other location, whom an Ipswich manager doesn't look after.
    protected async Task<string> AddWisbechStaffAsync()
    {
        string userId = await AddUserAsync("wisbechstaff", "Staff");

        await WithDbAsync(async (ctx, _) =>
        {
            (await ctx.UserLocationMemberships.SingleAsync(x => x.UserId == userId)).LocationId = Wisbech;
            await ctx.SaveChangesAsync();
        });

        return userId;
    }

    // A tool that answers with a list gives the array itself.
    protected static JsonElement[] Items(JsonElement answer, string? property = null) =>
        [.. (property is null ? answer : answer.GetProperty(property)).EnumerateArray()];

    protected static string? Value(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement found) && found.ValueKind != JsonValueKind.Null ? found.ToString() : null;

    protected static async Task AssertNotOfferedAsync(McpClient client, params string[] tools)
    {
        HashSet<string> offered = [.. (await client.ListToolsAsync()).Select(x => x.Name)];

        foreach (string tool in tools)
        {
            Assert.IsFalse(offered.Contains(tool), $"{tool} was offered.");
        }
    }
}
