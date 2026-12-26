using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Lanyard.Application.Services.Agents;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Agents;

// An AI agent must be able to do whatever the person it works as can do. So every method on every
// service interface is either called by an MCP tool or listed, with a reason, in Exempt/.
// Pending/ is what had no tool when this check was added. It only ever gets shorter.
[TestClass]
public partial class AgentToolCoverageTests
{
    [GeneratedRegex(@"\b(I[A-Z]\w*Service)\s+(\w+)\s*[,)]")]
    private static partial Regex InjectedService();

    private static readonly string Folder = Path.GetDirectoryName(ThisFile())!;

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static string[] ReadLists(string folder) =>
        [.. Directory.EnumerateFiles(Path.Combine(Folder, folder), "*.txt").SelectMany(File.ReadAllLines).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#'))];

    private static HashSet<string> ServiceMethods() =>
        [.. typeof(IAgentAccessKeyService).Assembly.GetExportedTypes()
            .Where(x => x.IsInterface && x.Name.EndsWith("Service", StringComparison.Ordinal))
            .SelectMany(x => x.GetMethods().Where(m => !m.IsSpecialName).Select(m => $"{x.Name}.{m.Name}"))];

    // Reads the tools' source: a service injected as "parties" is used wherever "parties.X(" appears.
    // The sign-in endpoints aren't tools: an agent can't do anything through them.
    private static HashSet<string> MethodsToolsCall()
    {
        string tools = Path.GetFullPath(Path.Combine(Folder, "..", "..", "Lanyard.Server", "LanyardMcp"));
        HashSet<string> called = [];

        foreach (string file in Directory.EnumerateFiles(tools, "*.cs", SearchOption.AllDirectories).Where(x => !x.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && Path.GetFileName(x) != "AgentOAuthEndpoints.cs"))
        {
            string source = File.ReadAllText(file);

            foreach (Match service in InjectedService().Matches(source))
            {
                foreach (Match call in Regex.Matches(source, $@"\b{service.Groups[2].Value}\s*\.\s*(\w+)"))
                {
                    called.Add($"{service.Groups[1].Value}.{call.Groups[1].Value}");
                }
            }
        }

        return called;
    }

    private static string Lines(IEnumerable<string> items) => string.Join(Environment.NewLine, items.Order());

    [TestMethod]
    public void EverythingAServiceCanDo_HasAnAgentToolOrAReason()
    {
        HashSet<string> listed = [.. ReadLists("Pending"), .. ReadLists("Exempt").Select(x => x.Split('|')[0].Trim())];
        string[] missing = [.. ServiceMethods().Except(MethodsToolsCall()).Except(listed)];

        Assert.AreEqual(0, missing.Length,
            $"AI agents can't do these yet. Add a tool in LanyardMcp/Tools (see the mcp-tools skill), or, if a person can't do it from a page either, "
            + $"add it to a file in Exempt/ with the reason:{Environment.NewLine}{Lines(missing)}");
    }

    [TestMethod]
    public void Lists_HaveNothingStaleAndEveryExemptionHasAReason()
    {
        HashSet<string> methods = ServiceMethods();
        HashSet<string> called = MethodsToolsCall();
        string[] pending = ReadLists("Pending");
        string[][] exempt = [.. ReadLists("Exempt").Select(x => x.Split('|', 2))];

        string[] stale = [.. pending.Concat(exempt.Select(x => x[0].Trim())).Where(x => !methods.Contains(x) || called.Contains(x))];
        Assert.AreEqual(0, stale.Length, $"Take these off the lists: a tool covers them now, or they no longer exist:{Environment.NewLine}{Lines(stale)}");

        string[] unexplained = [.. exempt.Where(x => x.Length < 2 || string.IsNullOrWhiteSpace(x[1])).Select(x => x[0])];
        Assert.AreEqual(0, unexplained.Length, $"Say why, after a |:{Environment.NewLine}{Lines(unexplained)}");
    }
}
