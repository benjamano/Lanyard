using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Parties;

// A location with one kiosk, and parties and games around noon on a Saturday in winter, when venue time and UTC are the same.
public abstract class PartyLaserGameTestBase
{
    protected const string Staff = "staff-1";
    protected static readonly DateTime Noon = new(2027, 1, 16, 12, 0, 0, DateTimeKind.Utc);

    protected DbContextOptions<ApplicationDbContext> Options { get; } = SchedulingTestHelpers.GetInMemoryOptions();
    private protected TestClock Clock { get; } = new(Noon.AddMinutes(90));
    protected PartyDayEventBus Events { get; } = new();
    protected bool SwitchedOn { get; set; } = true;
    protected Location Here { get; private set; } = default!;
    protected Guid Kiosk { get; private set; }

    [TestInitialize]
    public async Task SeedAsync()
    {
        (_, Here) = await SchedulingTestHelpers.SeedCompanyAsync(Options);
        Kiosk = await AddKioskAsync(Here);
    }

    protected PartyLaserGameService Service()
    {
        Mock<ICompanyFeatureService> features = new();
        features.Setup(x => x.IsEnabledForLocationAsync(It.IsAny<int>(), CompanyFeature.Parties)).ReturnsAsync(() => SwitchedOn);

        return new PartyLaserGameService(SchedulingTestHelpers.GetFactory(Options), features.Object, Events, Clock, NullLogger<PartyLaserGameService>.Instance);
    }

    protected async Task<Guid> AddKioskAsync(Location location, bool placed = true)
    {
        await using ApplicationDbContext ctx = new(Options);
        Client kiosk = new() { Id = Guid.NewGuid(), CompanyId = location.CompanyId, Name = "Arena", LocationId = placed ? location.Id : null };
        ctx.Clients.Add(kiosk);
        await ctx.SaveChangesAsync();

        return kiosk.Id;
    }

    protected async Task<PartyBooking> AddPartyAsync(Action<PartyBooking>? change = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = Here.CompanyId,
            LocationId = Here.Id,
            StartUtc = Noon,
            EndUtc = Noon.AddHours(2),
            PartyType = "Shoot and Slide",
            ChildName = "Isla",
            ContactName = "Sam Parent",
            ExpectedChildren = 12
        };
        change?.Invoke(party);

        await using ApplicationDbContext ctx = new(Options);
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();

        return party;
    }

    protected async Task ChangePartyAsync(Guid id, Action<PartyBooking> change)
    {
        await using ApplicationDbContext ctx = new(Options);
        change(await ctx.PartyBookings.SingleAsync(x => x.Id == id));
        await ctx.SaveChangesAsync();
    }

    // A ten-minute game starting this many minutes after noon. Without scores, Red's gun 1 wins with 100.
    protected async Task<Guid> AddGameAsync(int minutes, params (int Gun, Team? Team, int Score)[] scores) => await AddGameAsync(Kiosk, minutes, null, scores);

    protected async Task<Guid> AddGameAsync(Guid kiosk, int minutes, GameMode? mode, params (int Gun, Team? Team, int Score)[] scores)
    {
        await using ApplicationDbContext ctx = new(Options);
        GameResult game = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = (await ctx.Clients.SingleAsync(x => x.Id == kiosk)).CompanyId,
            ClientId = kiosk,
            StartedAtUtc = Noon.AddMinutes(minutes),
            PlayedAtUtc = Noon.AddMinutes(minutes + 10),
            DurationSeconds = 600,
            GameMode = mode,
            PlayerScores = [.. (scores.Length == 0 ? [(1, Team.Red, 100), (2, Team.Green, 50)] : scores)
                .Select(x => new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = x.Gun, Team = x.Team, Score = x.Score })]
        };
        ctx.GameResults.Add(game);
        await ctx.SaveChangesAsync();

        return game.Id;
    }

    protected async Task SetAsync(Action<PartyLocationSettings> change)
    {
        await using ApplicationDbContext ctx = new(Options);
        PartyLocationSettings? settings = await ctx.PartyLocationSettings.FirstOrDefaultAsync(x => x.LocationId == Here.Id);

        if (settings is null)
        {
            settings = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = Here.Id };
            ctx.PartyLocationSettings.Add(settings);
        }

        change(settings);
        await ctx.SaveChangesAsync();
    }

    protected async Task<List<PartyLaserGame>> LinksAsync()
    {
        await using ApplicationDbContext ctx = new(Options);

        return await ctx.PartyLaserGames.AsNoTracking().OrderBy(x => x.AddedUtc).ToListAsync();
    }

    protected static T Ok<T>(Result<T> result)
    {
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }
}
