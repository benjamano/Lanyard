using Lanyard.Application.Services;
using Lanyard.Application.Services.Projection.Bindings;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.DTO;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Projection.Bindings;

[TestClass]
public class LiveGameBindingSourceTests
{
    [TestMethod]
    [DataRow(120, "2 minutes")]
    [DataRow(60, "1 minute")]
    [DataRow(90, "1 minute 30 seconds")]
    [DataRow(45, "45 seconds")]
    [DataRow(1, "1 second")]
    [DataRow(0, null)]
    public void TimeLeft_IsSaidTheWayAPersonWould(int seconds, string? expected)
    {
        Assert.AreEqual(expected, GameTimeLeftBindingSource.Say(seconds));
    }

    [TestMethod]
    public void LeadingTeam_IsTheTeamWithMorePoints_AndNothingOnADraw()
    {
        PlayerScoreDTO Score(Team? team, int points) => new() { Team = team, Score = points };

        Assert.AreEqual("Red team", GameLeadingTeamBindingSource.Leader([Score(Team.Red, 500), Score(Team.Red, 300), Score(Team.Green, 700)]));
        Assert.IsNull(GameLeadingTeamBindingSource.Leader([Score(Team.Red, 500), Score(Team.Green, 500)]));
        Assert.IsNull(GameLeadingTeamBindingSource.Leader([Score(null, 900), Score(null, 100)]));
    }

    [TestMethod]
    public async Task Sources_ReadTheGameKiosk_OnlyWhileAGameIsOn_AndOnlyForItsOwnCompany()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        Guid arena = Guid.NewGuid();
        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = arena, CompanyId = company.Id, Name = "Arena", LocationId = location.Id });
            await ctx.SaveChangesAsync();
        }

        LaserGameStatusStore store = new();
        store.UpdateStatus(arena, new LaserGameStatusDTO { ClientId = arena, Status = GameStatus.InGame, TimeRemainingSeconds = 120 });

        GameTimeLeftBindingSource source = new(store, SchedulingTestHelpers.GetFactory(options));
        ProjectionBindingContext speakers = new(company.Id, location.Id, Guid.NewGuid(), DateTime.UtcNow, Purpose: BindingPurpose.Speech, GameClientId: arena);

        Assert.AreEqual("2 minutes", (await source.ResolveAsync(speakers, CancellationToken.None)).Data);
        Assert.IsNull((await source.ResolveAsync(speakers with { CompanyId = company.Id + 1 }, CancellationToken.None)).Data);

        store.UpdateStatus(arena, new LaserGameStatusDTO { ClientId = arena, Status = GameStatus.NotStarted, TimeRemainingSeconds = 120 });
        Assert.IsNull((await source.ResolveAsync(speakers, CancellationToken.None)).Data);
    }

    [TestMethod]
    public async Task Resolver_ReadsLiveGamePartsFreshEveryTime()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        Guid arena = Guid.NewGuid();
        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Clients.Add(new Client { Id = arena, CompanyId = company.Id, Name = "Arena", LocationId = location.Id });
            await ctx.SaveChangesAsync();
        }

        LaserGameStatusStore store = new();
        store.UpdateStatus(arena, new LaserGameStatusDTO { ClientId = arena, Status = GameStatus.InGame, TimeRemainingSeconds = 129 });

        ProjectionBindingResolver resolver = new([new GameTimeLeftBindingSource(store, SchedulingTestHelpers.GetFactory(options))],
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProjectionBindingResolver>.Instance)
        { CacheDuration = TimeSpan.FromMinutes(10) };
        ProjectionBindingContext context = new(company.Id, location.Id, Guid.NewGuid(), DateTime.UtcNow, Purpose: BindingPurpose.Speech, GameClientId: arena);

        Assert.AreEqual("2 minutes 9 seconds", await resolver.ResolveTextAsync(ProjectionBindingKeys.GameTimeLeft, context));

        store.UpdateStatus(arena, new LaserGameStatusDTO { ClientId = arena, Status = GameStatus.InGame, TimeRemainingSeconds = 120 });
        Assert.AreEqual("2 minutes", await resolver.ResolveTextAsync(ProjectionBindingKeys.GameTimeLeft, context));
    }
}

