using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// What comment.mjs makes of the scenarios' reports, and when already-passed.mjs lets an earlier run
// stand in for this one, run with Node as the workflow does.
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
    [DataRow(new string[0], "it didn't get as far as starting")]
    [DataRow(new[] { Skipped }, "## Virtual kiosk: nothing was tested")]
    [DataRow(new[] { Skipped, Skipped }, "## Virtual kiosk: nothing was tested")]
    public async Task ARunThatTestedNothing_FailsAndSaysSo(string[] reports, string says)
    {
        NodeResult result = await ReportOnAsync(reports);

        Assert.AreEqual(1, result.ExitCode);
        StringAssert.Contains(result.Output, says);
        Assert.AreEqual("", result.StepOutputs);
    }

    [TestMethod]
    [DataRow(true, "success", new[] { Passed, Passed })]
    [DataRow(false, "success", new[] { Passed, Skipped })]
    [DataRow(false, "success", new[] { Passed, Failed })]
    [DataRow(false, "failure", new[] { Passed, Passed })]
    public async Task OnlyARunWhereEverythingPassed_CanStandInForALaterOne(bool can, string status, string[] reports)
    {
        NodeResult result = await ReportOnAsync(reports, status);

        Assert.AreEqual(can ? "all-passed=true\n" : "", result.StepOutputs);
    }

    [TestMethod]
    public async Task AlreadyPassed_OnTheSameFiles_IsFound() =>
        Assert.AreEqual("https://example.com/run/7", await FindPassAsync());

    [TestMethod]
    public async Task AlreadyPassed_AfterFailingBefore_IsFound() =>
        Assert.AreEqual("https://example.com/run/7", await FindPassAsync("failed.push({ name: failName(tree), created_at: '2026-12-30T09:00:00Z' })"));

    [TestMethod]
    [DataRow("tree = 'b'.repeat(40)", DisplayName = "Different files")]
    [DataRow("artifact.expired = true", DisplayName = "It passed too long ago")]
    [DataRow("artifact.workflow_run.head_repository_id = 2", DisplayName = "It was a fork's run")]
    [DataRow("delete artifact.workflow_run", DisplayName = "Nothing says which run it was")]
    [DataRow("run.path = '.github/workflows/other.yml'", DisplayName = "It was another workflow's run")]
    [DataRow("jobs[0].conclusion = 'failure'", DisplayName = "It failed when it was run again")]
    [DataRow("jobs[0].conclusion = 'skipped'", DisplayName = "It didn't run the scenarios either")]
    [DataRow("jobs[0].conclusion = null", DisplayName = "It hasn't finished")]
    [DataRow("failed.push({ name: failName(tree), created_at: '2026-12-30T11:00:00Z' })", DisplayName = "They have failed since, in another run")]
    [DataRow("jobs = []", DisplayName = "It has no kiosk job")]
    [DataRow("github.rest.actions.listArtifactsForRepo = async () => { throw new Error('GitHub is down'); }", DisplayName = "GitHub doesn't answer")]
    [DataRow("context.eventName = 'workflow_dispatch'", DisplayName = "Somebody started this run by hand")]
    [DataRow("context.runAttempt = 2", DisplayName = "Somebody pressed Re-run")]
    public async Task AlreadyPassed_IfInAnyDoubt_TheScenariosRun(string difference) =>
        Assert.AreEqual("none", await FindPassAsync(difference));

    [TestMethod]
    public async Task AlreadyPassed_CommentsWithALinkToThatRun_AndSaysNothingRan()
    {
        string comment = await CommentAlreadyPassedAsync(existing: null);

        StringAssert.StartsWith(comment, "created <!-- lanyard-virtual-kiosk -->\n## Virtual kiosk: already passed on exactly these files\n");
        StringAssert.Contains(comment, "Nothing was run here.");
        StringAssert.Contains(comment, "[an earlier run for F-Room-Sizes](https://example.com/run/7)");
    }

    [TestMethod]
    public async Task AlreadyPassed_KeepsThatRunsOwnComment_WithItsPictures_AndNamesTheNewCommit()
    {
        const string Own = @"\n## Virtual kiosk: all 2 passed\n[Pictures](https://example.com/run/7#artifacts) · abcdef0";

        string comment = await CommentAlreadyPassedAsync(existing: Own);

        StringAssert.Contains(comment, "## Virtual kiosk: all 2 passed");
        StringAssert.EndsWith(comment, "(https://example.com/run/7#artifacts) · 1234567");
    }

    [TestMethod]
    [DataRow(@"\n## Virtual kiosk: all 2 passed\n[Pictures](https://example.com/run/6#artifacts) · abcdef0", DisplayName = "Another run's")]
    [DataRow(@"\n## Virtual kiosk: 1 of 2 failed\n[Pictures](https://example.com/run/7#artifacts) · abcdef0", DisplayName = "That run's, from before it was run again and passed")]
    public async Task AlreadyPassed_ReplacesAnyOtherComment(string existing) =>
        StringAssert.StartsWith(await CommentAlreadyPassedAsync(existing), "updated 5 <!-- lanyard-virtual-kiosk -->\n## Virtual kiosk: already passed on exactly these files\n");

    [TestMethod]
    public async Task AlreadyPassed_LeavesSomebodyElsesCopyOfTheCommentAlone()
    {
        const string Copy = @"\n## Virtual kiosk: all 2 passed\n[Pictures](https://example.com/run/7#artifacts) · abcdef0";

        StringAssert.StartsWith(await CommentAlreadyPassedAsync(Copy, author: "a-stranger"), "created ");
    }

    [TestMethod]
    public void TheReason_IsWhatTheScenarioSaid()
    {
        AssertInconclusiveException skipped = Assert.ThrowsExactly<AssertInconclusiveException>(() => Assert.Inconclusive("Too close to midnight. Try later."));

        Assert.AreEqual("Too close to midnight. Try later.", VirtualKioskScenario.WhySkipped(skipped));
        Assert.AreEqual("Too close to midnight", VirtualKioskScenario.WhySkipped(new AssertInconclusiveException("Too close to midnight")));
    }

    // GitHub's answers when an earlier run did pass on these files, with one thing about them changed.
    private static async Task<string> FindPassAsync(string difference = "")
    {
        NodeResult result = await RunModuleAsync($$"""
            import { findPass, passName, failName } from '{{ScriptUrl("already-passed.mjs")}}';
            let tree = 'a'.repeat(40);
            const artifact = { name: passName(tree), created_at: '2026-12-30T10:00:00Z', expired: false, workflow_run: { id: 7, repository_id: 1, head_repository_id: 1 } };
            const failed = [];
            const run = { id: 7, path: '.github/workflows/virtual-kiosk.yml', html_url: 'https://example.com/run/7', head_branch: 'F-Room-Sizes' };
            let jobs = [{ name: 'kiosk', conclusion: 'success' }, { name: 'comment', conclusion: 'failure' }];
            const context = { eventName: 'pull_request', runAttempt: 1, sha: 'c', repo: { owner: 'o', repo: 'r' } };
            const github = { rest: {
                git: { getCommit: async () => ({ data: { tree: { sha: tree } } }) },
                actions: {
                    listArtifactsForRepo: async ({ name }) => ({ data: { artifacts: [artifact, ...failed].filter(x => x.name === name) } }),
                    getWorkflowRun: async () => ({ data: run }),
                    listJobsForWorkflowRun: async () => ({ data: { jobs } }),
                },
            } };
            {{difference}};
            const found = await findPass({ github, context, core: { info() {}, warning() {} } });
            process.stdout.write(found?.url ?? 'none');
            """);

        Assert.AreEqual(0, result.ExitCode, result.Errors);
        return result.Output;
    }

    private static async Task<string> CommentAlreadyPassedAsync(string? existing, string author = "github-actions[bot]")
    {
        string comments = existing is null ? "[]" : $"[{{ id: 5, user: {{ login: '{author}' }}, body: '<!-- lanyard-virtual-kiosk --> {existing}' }}]";

        NodeResult result = await RunModuleAsync($$"""
            import { commentAlreadyPassed } from '{{ScriptUrl("comment.mjs")}}';
            const github = {
                paginate: async () => {{comments}},
                rest: { issues: {
                    createComment: async ({ body }) => process.stdout.write('created ' + body),
                    updateComment: async ({ comment_id, body }) => process.stdout.write('updated ' + comment_id + ' ' + body),
                } },
            };
            const context = { repo: { owner: 'o', repo: 'r' }, issue: { number: 1 }, payload: { pull_request: { head: { sha: '1234567890' } } } };
            await commentAlreadyPassed({ github, context, runUrl: 'https://example.com/run/7', branch: 'F-Room-Sizes' });
            """);

        Assert.AreEqual(0, result.ExitCode, result.Errors);
        return result.Output;
    }

    // From a file, as Windows can't pass a script with quotes in it on the command line intact.
    private static async Task<NodeResult> RunModuleAsync(string script)
    {
        string file = Path.Combine(Path.GetTempPath(), $"virtual-kiosk-{Guid.NewGuid():N}.mjs");
        await File.WriteAllTextAsync(file, script);

        try
        {
            return await RunNodeAsync(null, file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static async Task<string> CommentOnAsync(params string[] reports)
    {
        NodeResult result = await ReportOnAsync(reports);

        Assert.AreEqual(0, result.ExitCode, result.Errors);
        return result.Output;
    }

    private static async Task<NodeResult> ReportOnAsync(string[] reports, string status = "success")
    {
        string folder = Directory.CreateTempSubdirectory("virtual-kiosk-report").FullName;

        try
        {
            for (int i = 0; i < reports.Length; i++)
            {
                Directory.CreateDirectory(Path.Combine(folder, $"Scenario{i}"));
                await File.WriteAllTextAsync(Path.Combine(folder, $"Scenario{i}", "report.json"), reports[i]);
            }

            string stepOutputs = Path.Combine(folder, "step-outputs.txt");
            NodeResult result = await RunNodeAsync(stepOutputs, Script("comment.mjs"), folder, "https://example.com/run", status);

            return result with { StepOutputs = File.Exists(stepOutputs) ? await File.ReadAllTextAsync(stepOutputs) : "" };
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed record NodeResult(int ExitCode, string Output, string Errors, string StepOutputs = "");

    private static async Task<NodeResult> RunNodeAsync(string? stepOutputs, params string[] arguments)
    {
        using Process node = StartNode(stepOutputs, arguments);
        Task<string> output = node.StandardOutput.ReadToEndAsync();
        Task<string> errors = node.StandardError.ReadToEndAsync();
        await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        return new NodeResult(node.ExitCode, (await output).Replace("\r\n", "\n"), await errors);
    }

    private static Process StartNode(string? stepOutputs, string[] arguments)
    {
        ProcessStartInfo start = new("node", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };

        // Never the ones of the CI job these tests are running in.
        start.Environment.Remove("GITHUB_OUTPUT");
        start.Environment.Remove("GITHUB_RUN_ATTEMPT");

        if (stepOutputs is not null)
        {
            start.Environment["GITHUB_OUTPUT"] = stepOutputs;
        }

        try
        {
            return Process.Start(start)!;
        }
        // CI's machines all have Node, so there it's a failure rather than a skip.
        catch (System.ComponentModel.Win32Exception) when (Environment.GetEnvironmentVariable("CI") is null)
        {
            Assert.Inconclusive("Node isn't installed on this PC.");
            throw;
        }
    }

    private static string Script(string name, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "../../../.github/scripts/virtual-kiosk", name));

    private static string ScriptUrl(string name) => new Uri(Script(name)).AbsoluteUri;
}
