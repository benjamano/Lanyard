using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// What comment.mjs makes of the scenarios' reports, run with Node as the workflow does.
[TestClass]
public class VirtualKioskReportTests
{
    private const string Passed = """{ "name": "Shows its show", "passed": true, "seconds": 20, "failure": null, "skipped": null, "notes": [], "pictures": [] }""";
    private const string Failed = """{ "name": "Plays music", "passed": false, "seconds": 30, "failure": "It went quiet", "skipped": null, "notes": [], "pictures": [] }""";
    private const string Skipped = """{ "name": "Shows Party day", "passed": false, "seconds": 2, "failure": null, "skipped": "Too close to midnight.", "notes": [], "pictures": [] }""";

    [TestMethod]
    public async Task AScenarioThatSkippedItself_IsListedAsSkipped_WithItsReason()
    {
        string comment = await CommentOnAsync(Passed, Skipped);

        StringAssert.Contains(comment, "## Virtual kiosk: all 1 passed, 1 skipped");
        StringAssert.Contains(comment, "| ⏭️ | Shows Party day | 2 s |");
        StringAssert.Contains(comment, "- **Shows Party day**: Too close to midnight.");
        Assert.DoesNotContain("❌", comment);
    }

    [TestMethod]
    public async Task AFailure_IsCountedApartFromTheSkipped_AndComesFirst()
    {
        string comment = await CommentOnAsync(Passed, Skipped, Failed);

        StringAssert.Contains(comment, "## Virtual kiosk: 1 of 2 failed, 1 skipped");
        StringAssert.Contains(comment, "It went quiet");
        Assert.IsLessThan(comment.IndexOf("⏭️", StringComparison.Ordinal), comment.IndexOf("❌", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task NothingSkipped_SaysNothingAboutIt()
    {
        string comment = await CommentOnAsync(Passed);

        StringAssert.Contains(comment, "## Virtual kiosk: all 1 passed\n");
        Assert.DoesNotContain("kipped", comment);
    }

    [TestMethod]
    public void TheReason_IsWhatTheScenarioSaid()
    {
        AssertInconclusiveException skipped = Assert.ThrowsExactly<AssertInconclusiveException>(() => Assert.Inconclusive("Too close to midnight. Try later."));

        Assert.AreEqual("Too close to midnight. Try later.", VirtualKioskScenario.WhySkipped(skipped));
        Assert.AreEqual("Too close to midnight", VirtualKioskScenario.WhySkipped(new AssertInconclusiveException("Too close to midnight")));
    }

    private static async Task<string> CommentOnAsync(params string[] reports)
    {
        string folder = Directory.CreateTempSubdirectory("virtual-kiosk-report").FullName;

        try
        {
            for (int i = 0; i < reports.Length; i++)
            {
                Directory.CreateDirectory(Path.Combine(folder, $"Scenario{i}"));
                await File.WriteAllTextAsync(Path.Combine(folder, $"Scenario{i}", "report.json"), reports[i]);
            }

            using Process node = StartNode(Script(), folder, "https://example.com/run", "success");
            Task<string> output = node.StandardOutput.ReadToEndAsync();
            Task<string> errors = node.StandardError.ReadToEndAsync();
            await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.AreEqual(0, node.ExitCode, await errors);
            return (await output).Replace("\r\n", "\n");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static Process StartNode(params string[] arguments)
    {
        try
        {
            return Process.Start(new ProcessStartInfo("node", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            })!;
        }
        // CI's machines all have Node, so there it's a failure rather than a skip.
        catch (System.ComponentModel.Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Inconclusive("Node isn't installed on this PC.");
            throw;
        }
    }

    private static string Script([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "../../../.github/scripts/virtual-kiosk/comment.mjs"));
}
