using Lanyard.Tests.Services.Projection.Shows;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Projection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Projection;

/// <summary>
/// Play a Video steps with Wait Until Video Ends. Every program here is: 0 Show Text, 1 Play a
/// Video (fixed time 200ms), 2 Show Text, played once, so "moved on" means the run reached step 2.
/// </summary>
[TestClass]
public class ProjectionProgramRunnerVideoEndWaitTests
{
    private sealed record Seeded(Guid ClientId, Guid ProgramId);

    private static DbContextOptions<ApplicationDbContext> GetInMemoryOptions() =>
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static ProjectionProgramRunnerService CreateRunner(DbContextOptions<ApplicationDbContext> options, int loadTimeoutMs = 5000, int endGraceMs = 5000, int unknownLengthMs = 5000)
    {
        Mock<ISystemDbContextFactory> factoryMock = new();
        factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options));

        return new ProjectionProgramRunnerService(
            factoryMock.Object,
            new ProjectionBindingResolver([], Mock.Of<ILogger<ProjectionBindingResolver>>()),
            Mock.Of<ILogger<ProjectionProgramRunnerService>>(),
            new LaserGameStatusStore(),
            TestShowConversion.Real(factoryMock.Object),
            TestShowConversion.Events())
        {
            VideoLoadTimeout = TimeSpan.FromMilliseconds(loadTimeoutMs),
            VideoEndGrace = TimeSpan.FromMilliseconds(endGraceMs),
            VideoUnknownLengthTimeout = TimeSpan.FromMilliseconds(unknownLengthMs)
        };
    }

    private static async Task<Seeded> SeedAsync(DbContextOptions<ApplicationDbContext> options, string? waitUntilEnd = "true", bool hasVideo = true)
    {
        Guid clientId = Guid.NewGuid();
        Guid programId = Guid.NewGuid();
        Guid showTextId = Guid.NewGuid();
        Guid videoTemplateId = Guid.NewGuid();
        Guid videoStepId = Guid.NewGuid();

        await using ApplicationDbContext context = new(options);

        context.Clients.Add(new Client { Id = clientId, CompanyId = 0, Name = "Projector" });

        ProjectionProgramStepTemplateParameter Parameter(string name, string dataType) =>
            new() { Id = Guid.NewGuid(), TemplateId = videoTemplateId, Name = name, DataType = dataType, IsActive = true };

        ProjectionProgramStepTemplateParameter videoParameter = Parameter(ProjectionParameterNames.Video, "File");
        ProjectionProgramStepTemplateParameter waitParameter = Parameter(ProjectionParameterNames.WaitUntilVideoEnds, "Boolean");

        context.ProjectionProgramStepTemplates.AddRange(
            new ProjectionProgramStepTemplate { Id = showTextId, Name = ProjectionTemplateNames.ShowText, IsActive = true },
            new ProjectionProgramStepTemplate
            {
                Id = videoTemplateId,
                Name = ProjectionTemplateNames.PlayVideo,
                IsActive = true,
                Parameters = [videoParameter, waitParameter]
            });

        context.ProjectionPrograms.Add(new ProjectionProgram { Id = programId, Name = "Briefing", IsActive = true });

        context.ProjectionProgramSteps.AddRange(
            new ProjectionProgramStep { Id = Guid.NewGuid(), ProjectionProgramId = programId, TemplateId = showTextId, SortOrder = 0, HoldForMilliseconds = 100, IsActive = true },
            new ProjectionProgramStep
            {
                Id = videoStepId,
                ProjectionProgramId = programId,
                TemplateId = videoTemplateId,
                SortOrder = 1,
                HoldForMilliseconds = 200,
                IsActive = true,
                ParameterValues =
                [
                    new ProjectionProgramParameterValue { Id = Guid.NewGuid(), ProjectionProgramStepId = videoStepId, ParameterId = videoParameter.Id, Value = hasVideo ? Guid.NewGuid().ToString() : null },
                    new ProjectionProgramParameterValue { Id = Guid.NewGuid(), ProjectionProgramStepId = videoStepId, ParameterId = waitParameter.Id, Value = waitUntilEnd }
                ]
            },
            new ProjectionProgramStep { Id = Guid.NewGuid(), ProjectionProgramId = programId, TemplateId = showTextId, SortOrder = 2, HoldForMilliseconds = 60000, IsActive = true });

        await context.SaveChangesAsync();

        return new Seeded(clientId, programId);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    private static int? StepIndex(ProjectionProgramRunnerService runner, Seeded seed) =>
        runner.GetRunningState(seed.ClientId, 0)?.CurrentStepIndex;

    // The announcement the kiosk page drew, which its reports are made against.
    private static int Sequence(ProjectionProgramRunnerService runner, Seeded seed) =>
        runner.GetRunningState(seed.ClientId, 0)!.StepSequence;

    private static async Task<Guid> StartAndReachTheVideoAsync(ProjectionProgramRunnerService runner, Seeded seed)
    {
        Result<Guid> started = await runner.StartAsync(seed.ClientId, 0, seed.ProgramId, false, 0, false);

        Assert.IsTrue(started.IsSuccess, started.Error);
        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 1), "The run never reached the video step.");

        return started.Data;
    }

    [TestMethod]
    public async Task VideoStep_HoldsPastItsFixedTime_UntilTheVideoEnds()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        Assert.IsTrue(runner.ReportVideoLoaded(seed.ClientId, 0, runId, Sequence(runner, seed), 120).IsSuccess);

        // Well past the step's 200ms fixed time.
        await Task.Delay(700);
        Assert.AreEqual(1, StepIndex(runner, seed));

        Assert.IsTrue(runner.ReportVideoEnded(seed.ClientId, 0, runId, Sequence(runner, seed)).IsSuccess);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2), "The step didn't move on when the video ended.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_WithTheSwitchOff_KeepsItsFixedTime()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options, waitUntilEnd: "false");
        ProjectionProgramRunnerService runner = CreateRunner(options);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 2000), "A normal video step should move on after its fixed time.");
        Assert.IsFalse(runner.ReportVideoEnded(seed.ClientId, 0, runId, Sequence(runner, seed)).IsSuccess);
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_WithNoVideoChosen_KeepsItsFixedTime()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options, hasVideo: false);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        await StartAndReachTheVideoAsync(runner, seed);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 2000), "A step with nothing to finish shouldn't wait for it.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_IgnoresReportsForAnotherRunOrStep()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        int sequence = Sequence(runner, seed);

        Assert.IsFalse(runner.ReportVideoEnded(seed.ClientId, 0, Guid.NewGuid(), sequence).IsSuccess, "Another run's report was taken.");
        Assert.IsFalse(runner.ReportVideoEnded(seed.ClientId, 0, runId, sequence - 1).IsSuccess, "A report for an earlier step was taken.");
        Assert.IsFalse(runner.ReportVideoEnded(seed.ClientId, 1, runId, sequence).IsSuccess, "A report for another display was taken.");

        await Task.Delay(500);
        Assert.AreEqual(1, StepIndex(runner, seed));
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_GivesUp_WhenTheVideoNeverLoads()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options, loadTimeoutMs: 400);

        await StartAndReachTheVideoAsync(runner, seed);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 3000), "The step should give up when nothing reports the video.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_OnceItsLengthIsKnown_WaitsForTheLengthPlusGrace()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options, loadTimeoutMs: 200, endGraceMs: 300);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        Assert.IsTrue(runner.ReportVideoLoaded(seed.ClientId, 0, runId, Sequence(runner, seed), 0.6).IsSuccess);

        // Past the load timeout, short of 0.6s + 0.3s.
        await Task.Delay(500);
        Assert.AreEqual(1, StepIndex(runner, seed), "A known length should replace the load timeout.");

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 3000), "The step should give up once the length plus grace has gone.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_WithAnUnknownLength_WaitsPastTheLoadTimeout_ForItsOwnCap()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options, loadTimeoutMs: 200, unknownLengthMs: 900);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        // A recorded WebM: loaded and playing, but the browser can't say how long it is.
        Assert.IsTrue(runner.ReportVideoLoaded(seed.ClientId, 0, runId, Sequence(runner, seed), double.PositiveInfinity).IsSuccess);

        await Task.Delay(500);
        Assert.AreEqual(1, StepIndex(runner, seed), "A loaded video of unknown length was cut off by the load timeout.");

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 3000), "The step should give up at the unknown-length cap.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_LengthAndGrace_CountFromWhenTheVideoLoaded()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options, loadTimeoutMs: 5000, endGraceMs: 200);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        // A slow load: the 0.4s video only loads after 0.6s.
        await Task.Delay(600);
        Assert.IsTrue(runner.ReportVideoLoaded(seed.ClientId, 0, runId, Sequence(runner, seed), 0.4).IsSuccess);

        // 0.7s into the step: past length + grace counted from the step's start, short of it
        // counted from the load.
        await Task.Delay(100);
        Assert.AreEqual(1, StepIndex(runner, seed), "A slow load ate into the video's time.");

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2, 3000));
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_ALateEndFromThePreviousPass_DoesNotEndTheNextOne()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);
        int firstPass = Sequence(runner, seed);

        // Skip back onto the same step: a new pass, same index.
        runner.SkipToStep(seed.ClientId, 0, 1);
        Assert.IsTrue(await WaitUntilAsync(() => Sequence(runner, seed) > firstPass));

        Assert.IsFalse(runner.ReportVideoEnded(seed.ClientId, 0, runId, firstPass).IsSuccess, "The previous pass's end was taken.");

        await Task.Delay(400);
        Assert.AreEqual(1, StepIndex(runner, seed));
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task VideoStep_EndedWhilePaused_MovesOnOnlyAfterResume()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        Guid runId = await StartAndReachTheVideoAsync(runner, seed);

        runner.Pause(seed.ClientId, 0);
        Assert.IsTrue(runner.ReportVideoEnded(seed.ClientId, 0, runId, Sequence(runner, seed)).IsSuccess);

        await Task.Delay(400);
        Assert.AreEqual(1, StepIndex(runner, seed), "A paused program shouldn't move on.");

        runner.Resume(seed.ClientId, 0);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2), "The remembered end should move on after resuming.");
        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task StepSequence_CountsEveryAnnouncement_IncludingTheSameStepOnTheNextPass()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        // Played twice, so the video step comes round again with the same index.
        Result<Guid> started = await runner.StartAsync(seed.ClientId, 0, seed.ProgramId, false, 1, false);
        Assert.IsTrue(started.IsSuccess, started.Error);

        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 1));
        int firstPass = runner.GetRunningState(seed.ClientId, 0)!.StepSequence;
        Assert.AreEqual(2, firstPass);

        runner.ReportVideoEnded(seed.ClientId, 0, started.Data, Sequence(runner, seed));
        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 2));

        runner.SkipToStep(seed.ClientId, 0, 1);
        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 1));
        Assert.IsTrue(runner.GetRunningState(seed.ClientId, 0)!.StepSequence > firstPass, "Coming back to the same step should count as a new announcement.");

        runner.Stop(seed.ClientId, 0);
    }

    [TestMethod]
    public async Task TriggeredBriefing_CompletesNaturally_WhenTheVideoEnds()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        Seeded seed = await SeedAsync(options);
        ProjectionProgramRunnerService runner = CreateRunner(options);

        // Video last, so its end finishes a temporary (button-triggered) run.
        await using (ApplicationDbContext context = new(options))
        {
            ProjectionProgramStep last = await context.ProjectionProgramSteps.SingleAsync(s => s.SortOrder == 2);
            context.ProjectionProgramSteps.Remove(last);
            await context.SaveChangesAsync();
        }

        bool completed = false;
        runner.OnProgramCompletedNaturally += (clientId, _, _) => completed |= clientId == seed.ClientId;

        Result<Guid> started = await runner.StartAsync(seed.ClientId, 0, seed.ProgramId, false, 0, true);
        Assert.IsTrue(started.IsSuccess, started.Error);
        Assert.IsTrue(await WaitUntilAsync(() => StepIndex(runner, seed) == 1));

        await Task.Delay(400);
        Assert.IsFalse(completed, "The briefing closed before its video ended.");

        runner.ReportVideoEnded(seed.ClientId, 0, started.Data, Sequence(runner, seed));

        Assert.IsTrue(await WaitUntilAsync(() => completed), "The briefing didn't finish when its video ended.");
    }
}
