using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace Lanyard.Tests.Postgres;

// The exclusion constraint that stops one person having two live time-off requests for the same
// day. It only exists in a raw-SQL migration, so InMemory has never seen it. TimeOffService relies
// on it to settle a race between two submits, catching the ExclusionViolation it raises.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresTimeOffOverlapTests
{
    private sealed record Seeded(Location Location, UserProfile Amy, UserProfile Tom, TimeOffType Holiday);

    private static async Task<Seeded> SeedAsync(PostgresTestDatabase db)
    {
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(db.Options);
        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(db.Options, location, "Amy");
        UserProfile tom = await SchedulingTestHelpers.SeedUserAsync(db.Options, location, "Tom");

        await using ApplicationDbContext ctx = db.CreateContext();
        TimeOffType holiday = new() { Id = Guid.NewGuid(), CompanyId = company.Id, Name = "Holiday", IsPaid = true };
        ctx.TimeOffTypes.Add(holiday);
        await ctx.SaveChangesAsync();

        return new Seeded(location, amy, tom, holiday);
    }

    private static TimeOffRequest Request(Seeded s, UserProfile user, DateOnly start, DateOnly end, TimeOffStatus status = TimeOffStatus.Pending) => new()
    {
        Id = Guid.NewGuid(),
        UserId = user.Id,
        TimeOffTypeId = s.Holiday.Id,
        LocationId = s.Location.Id,
        StartDate = start,
        EndDate = end,
        Hours = 8,
        Status = status,
        RequestedDateUtc = DateTime.UtcNow
    };

    private static async Task SaveAsync(PostgresTestDatabase db, TimeOffRequest request)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        ctx.TimeOffRequests.Add(request);
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task OverlappingLiveRequests_ForOnePerson_AreRefusedByTheDatabase()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded s = await SeedAsync(db);

        await SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 5), TimeOffStatus.Approved));

        // Shares only the last day (the range is inclusive at both ends).
        DbUpdateException ex = await Assert.ThrowsExactlyAsync<DbUpdateException>(() =>
            SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 5), new DateOnly(2027, 3, 6))));

        // The exact shape TimeOffService's catch filter matches on.
        Assert.IsInstanceOfType<PostgresException>(ex.InnerException);
        Assert.AreEqual(PostgresErrorCodes.ExclusionViolation, ((PostgresException)ex.InnerException!).SqlState);
    }

    [TestMethod]
    public async Task AdjacentDays_OtherPeople_AndDecidedRequests_AreAllowed()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded s = await SeedAsync(db);

        await SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 5)));

        // The day after, someone else on the same days, and requests no longer live.
        await SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 6), new DateOnly(2027, 3, 6)));
        await SaveAsync(db, Request(s, s.Tom, new DateOnly(2027, 3, 1), new DateOnly(2027, 3, 5)));
        await SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 2), new DateOnly(2027, 3, 3), TimeOffStatus.Rejected));
        await SaveAsync(db, Request(s, s.Amy, new DateOnly(2027, 3, 2), new DateOnly(2027, 3, 3), TimeOffStatus.Cancelled));

        await using ApplicationDbContext ctx = db.CreateContext();
        Assert.AreEqual(5, await ctx.TimeOffRequests.CountAsync());
    }
}
