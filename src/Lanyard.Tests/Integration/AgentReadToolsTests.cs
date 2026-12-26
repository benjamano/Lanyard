using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentReadToolsTests : AgentWorkTestBase
{
    // Every detail is optional, but one of them has to be given.
    private static readonly string[] _needOneOf = ["lanyard_files_used_by", "lanyard_lighting_library", "lanyard_training_assignments"];

    // A tool whose service isn't registered, or whose answer can't be turned into JSON, fails here.
    [TestMethod]
    public async Task EveryReadToolThatNeedsNoDetails_Answers()
    {
        foreach (CompanyFeature feature in Enum.GetValues<CompanyFeature>())
        {
            await TurnOnAsync(feature);
        }

        (_, McpClient client) = await SignInAsync("agentsweep", "Admin", LanyardRoles.PlatformAdmin);
        await using McpClient _c = client;
        List<string> failed = [];
        int called = 0;

        foreach (McpClientTool tool in await client.ListToolsAsync())
        {
            if (tool.ProtocolTool.Annotations?.ReadOnlyHint != true || tool.ProtocolTool.Annotations.OpenWorldHint == true || _needOneOf.Contains(tool.Name)
                || (tool.JsonSchema.TryGetProperty("required", out JsonElement required) && required.GetArrayLength() > 0))
            {
                continue;
            }

            CallToolResult result = await CallRawAsync(client, tool.Name);
            called++;

            if (result.IsError == true)
            {
                failed.Add($"{tool.Name}: {Text(result)}");
            }
        }

        Assert.AreEqual(0, failed.Count, string.Join(Environment.NewLine, failed));
        Assert.IsTrue(called > 20, $"Only {called} were called.");
    }
}
