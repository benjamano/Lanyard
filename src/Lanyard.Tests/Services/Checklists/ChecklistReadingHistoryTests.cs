using Lanyard.Application.Services;
using Lanyard.Application.Services.Checklists;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Checklists;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Lanyard.Tests.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System.Text;

namespace Lanyard.Tests.Services.Checklists;

// A task's readings history and its CSV: who may see it, which readings it holds and in what order.
[TestClass]
public class ChecklistReadingHistoryTests
{
    // Saturday 21 Nov 2026, 10:00 GMT.
    private static readonly DateTime Now = new(2026, 11, 21, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 11, 21);

    private sealed record World(
        DbContextOptions<ApplicationDbContext> Options,
        ChecklistRunService Service,
        Location Ipswich,
        Location Wisbech,
        ChecklistTask Fridge,
        ChecklistTask Unlock,
        UserProfile Amy);

    private static async Task<World> SeedAsync()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location ipswich) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        Location wisbech;
        await using (ApplicationDbContext ctx = new(options))
        {
            wisbech = new Location { CompanyId = company.Id, Name = "Wisbech", IsActive = true };
            ctx.Locations.Add(wisbech);
            await ctx.SaveChangesAsync();
            await TestFeatures.SwitchOnEverywhereAsync(ctx);
        }

        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(options, ipswich, "Amy");

        ChecklistTask fridge = new()
        {
            Id = Guid.NewGuid(), ChecklistId = Guid.Empty, Title = "Fridge, back bar", SortOrder = 0,
            Response = ChecklistResponse.Number, Unit = "°C", MinReading = 0m, MaxReading = 5m
        };
        ChecklistTask unlock = new() { Id = Guid.NewGuid(), ChecklistId = Guid.Empty, Title = "Unlock", SortOrder = 1 };

        Checklist opening = new()
        {
            Id = Guid.NewGuid(), CompanyId = company.Id, LocationId = ipswich.Id, Name = "Opening",
            CreateDate = Now.AddDays(-200), Tasks = [fridge, unlock]
        };

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Checklists.Add(opening);
            await ctx.SaveChangesAsync();
        }

        TestClock clock = new(Now);
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(options));

        ChecklistRunService service = new(factory.Object, Mock.Of<IClockInTerminalService>(), Mock.Of<ITimeEntryService>(),
            new TerminalEphemeralTokenService(clock), new Lanyard.Application.Services.VideoStreaming.VideoStreamTokenService(),
            Mock.Of<IProjectionProgramRunnerService>(), Mock.Of<IWidgetVisibilityService>(), new RecordingAlertWriter(),
            clock, NullLogger<ChecklistRunService>.Instance);

        return new World(options, service, ipswich, wisbech, fridge, unlock, amy);
    }

    // A day's run at a location with one reading of the fridge, judged against the given range.
    private static async Task AddReadingAsync(World w, Location location, DateOnly day, decimal reading, decimal? min = 0m, decimal? max = 5m,
        bool live = true, string? note = null, int hour = 9, string unit = "°C")
    {
        await using ApplicationDbContext ctx = new(w.Options);

        Guid checklistId = await ctx.ChecklistTasks.IgnoreQueryFilters().Where(x => x.Id == w.Fridge.Id).Select(x => x.ChecklistId).SingleAsync();

        ChecklistRun run = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            LocationId = location.Id,
            ChecklistId = checklistId,
            VenueDate = day,
            Name = "Opening",
            CreateDate = Now
        };

        ChecklistRunItem item = new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, TaskId = w.Fridge.Id, Title = w.Fridge.Title, Response = ChecklistResponse.Number,
            Unit = unit, MinReading = min, MaxReading = max
        };

        ctx.ChecklistRuns.Add(run);
        ctx.ChecklistRunItems.Add(item);
        ctx.ChecklistCompletions.Add(new ChecklistCompletion
        {
            RunItemId = item.Id,
            UserId = w.Amy.Id,
            CompletedUtc = RotaTime.ToUtc(day, new TimeOnly(hour, 0)),
            Method = ChecklistCompletionMethod.Phone,
            Reading = reading,
            Note = note,
            IsActive = live,
            UndoneUtc = live ? null : Now
        });

        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task History_HoldsTheLocationsLiveReadings_OldestFirst_EachJudgedByItsOwnDay()
    {
        World w = await SeedAsync();
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-1), 3m);
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-3), 7m, note: "Door left open");
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-2), 6m, max: 8m); // that day the range was 0-8
        await AddReadingAsync(w, w.Ipswich, Today, 2m, live: false);        // taken back
        await AddReadingAsync(w, w.Wisbech, Today.AddDays(-1), 99m);        // another location's run of the same task

        Result<ChecklistReadingHistory> result = await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich),
            w.Fridge.Id, Today.AddDays(-29), Today);

        Assert.IsTrue(result.IsSuccess, result.Error);
        ChecklistReadingHistory history = result.Data!;

        CollectionAssert.AreEqual(new[] { 7m, 6m, 3m }, history.Points.Select(x => x.Reading).ToArray());
        CollectionAssert.AreEqual(new[] { ChecklistReadingStatus.TooHigh, ChecklistReadingStatus.InRange, ChecklistReadingStatus.InRange },
            history.Points.Select(x => x.Status).ToArray());
        Assert.AreEqual(1, history.OutOfRangeCount);
        Assert.AreEqual("Door left open", history.Points[0].Note);
        StringAssert.Contains(history.Points[0].TickedBy, "Amy");
        Assert.AreEqual("°C", history.Unit);
        Assert.AreEqual(5m, history.MaxReading, "The task's range now.");
    }

    [TestMethod]
    public async Task History_IsForTheLocationsManagersAndAdmins_Only()
    {
        World w = await SeedAsync();

        Assert.IsTrue((await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.AdminScope, w.Fridge.Id, Today.AddDays(-6), Today)).IsSuccess);
        Assert.IsTrue((await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich), w.Fridge.Id, Today.AddDays(-6), Today)).IsSuccess);

        Result<ChecklistReadingHistory> otherManager = await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.ManagerScopeFor(w.Wisbech),
            w.Fridge.Id, Today.AddDays(-6), Today);
        Assert.IsFalse(otherManager.IsSuccess);
        StringAssert.Contains(otherManager.Error, "wasn't found", "Another location's task looks the same as no task.");

        Assert.IsFalse((await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.StaffScopeFor(w.Ipswich), w.Fridge.Id, Today.AddDays(-6), Today)).IsSuccess);
    }

    [TestMethod]
    public async Task History_RefusesBadDates_AndTasksWithoutReadings()
    {
        World w = await SeedAsync();
        LocationScope manager = SchedulingTestHelpers.ManagerScopeFor(w.Ipswich);

        Assert.IsFalse((await w.Service.GetReadingHistoryAsync(manager, w.Fridge.Id, Today, Today.AddDays(-1))).IsSuccess);
        Assert.IsFalse((await w.Service.GetReadingHistoryAsync(manager, w.Fridge.Id, Today.AddDays(-92), Today)).IsSuccess, "93 days is too many.");
        Assert.IsTrue((await w.Service.GetReadingHistoryAsync(manager, w.Fridge.Id, Today.AddDays(-91), Today)).IsSuccess, "92 days is the limit.");

        Result<ChecklistReadingHistory> future = await w.Service.GetReadingHistoryAsync(manager, w.Fridge.Id, Today.AddDays(-6), Today.AddDays(10));
        Assert.AreEqual(Today, future.Data!.To, "Nothing after today.");

        Result<ChecklistReadingHistory> tick = await w.Service.GetReadingHistoryAsync(manager, w.Unlock.Id, Today.AddDays(-6), Today);
        Assert.IsFalse(tick.IsSuccess);
        StringAssert.Contains(tick.Error, "number reading");
    }

    [TestMethod]
    public async Task Csv_HasOneRowPerReading_WithNotesMadeSafe()
    {
        World w = await SeedAsync();
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-1), -1.5m, note: "=Moved stock, \"quickly\"");
        await AddReadingAsync(w, w.Ipswich, Today, 4m, hour: 8);

        Result<ChecklistExportFile> file = await w.Service.ExportReadingsCsvAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich),
            w.Fridge.Id, Today.AddDays(-6), Today);

        Assert.IsTrue(file.IsSuccess, file.Error);
        Assert.AreEqual("text/csv", file.Data!.ContentType);
        Assert.AreEqual("readings-fridge-back-bar-2026-11-15-to-2026-11-21.csv", file.Data.FileName);

        string[] lines = Encoding.UTF8.GetString(file.Data.Content).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual(3, lines.Length);
        Assert.AreEqual(string.Join(',', ChecklistReadingsExportBuilder.Header), lines[0]);

        StringAssert.StartsWith(lines[1], "2026-11-20,09:00,Play2Day Ipswich,Opening,\"Fridge, back bar\",-1.5,°C,0,5,Too low,");
        StringAssert.EndsWith(lines[1], ",Phone,\"'=Moved stock, \"\"quickly\"\"\"", "A note can't run as a formula, and its quotes and comma are escaped.");
        StringAssert.StartsWith(lines[2], "2026-11-21,08:00,Play2Day Ipswich,Opening,\"Fridge, back bar\",4,°C,0,5,In range,");
    }

    [TestMethod]
    public async Task History_OfATaskNoLongerANumber_KeepsItsReadings()
    {
        World w = await SeedAsync();
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-1), 3m);

        await using (ApplicationDbContext ctx = new(w.Options))
        {
            ChecklistTask fridge = await ctx.ChecklistTasks.IgnoreQueryFilters().SingleAsync(x => x.Id == w.Fridge.Id);
            fridge.Response = ChecklistResponse.Tick;
            fridge.MinReading = null;
            fridge.MaxReading = null;
            await ctx.SaveChangesAsync();
        }

        Result<ChecklistReadingHistory> result = await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich),
            w.Fridge.Id, Today.AddDays(-6), Today);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(3m, result.Data!.Points.Single().Reading, "The evidence stays readable after the task changes.");
    }

    [TestMethod]
    public async Task EachReading_KeepsTheUnitItWasTakenIn()
    {
        World w = await SeedAsync();
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-2), 39m, min: 32m, max: 40m, unit: "°F");
        await AddReadingAsync(w, w.Ipswich, Today.AddDays(-1), 4m);

        Result<ChecklistReadingHistory> history = await w.Service.GetReadingHistoryAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich),
            w.Fridge.Id, Today.AddDays(-6), Today);
        CollectionAssert.AreEqual(new[] { "°F", "°C" }, history.Data!.Points.Select(x => x.Unit).ToArray());
        Assert.AreEqual(ChecklistReadingStatus.InRange, history.Data.Points[0].Status, "39 °F is fine against that day's 32-40 °F.");

        Result<ChecklistExportFile> file = await w.Service.ExportReadingsCsvAsync(SchedulingTestHelpers.ManagerScopeFor(w.Ipswich),
            w.Fridge.Id, Today.AddDays(-6), Today);
        string csv = Encoding.UTF8.GetString(file.Data!.Content);
        StringAssert.Contains(csv, ",39,°F,32,40,In range,");
    }

    [TestMethod]
    public void FileName_FallsBackWhenTheTitleHasNoLettersOrDigits()
    {
        ChecklistReadingHistory history = new(Guid.NewGuid(), Guid.NewGuid(), "?! —", "Opening", 1, "Play2Day Ipswich", "°C", null, null,
            Today.AddDays(-6), Today, []);

        Assert.AreEqual("readings-task-2026-11-15-to-2026-11-21.csv", ChecklistReadingsExportBuilder.Build(history).FileName);
    }
}
