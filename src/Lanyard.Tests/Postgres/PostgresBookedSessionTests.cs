using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// Two imports at once must not leave the same session in twice, or its people would be counted twice.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresBookedSessionTests
{
    [TestMethod]
    public async Task SameSessionTwice_IsRefused_ButAnotherTimeOrLocationIsnt()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext ctx = db.CreateContext();
        Company company = new() { Name = "Company A", IsActive = true };
        Location here = new() { Name = "Here", CompanyId = 0, Company = company, IsActive = true }, there = new() { Name = "There", CompanyId = 0, Company = company, IsActive = true };
        ctx.Locations.AddRange(here, there);
        await ctx.SaveChangesAsync();
        DateTime start = new(2027, 3, 6, 10, 0, 0, DateTimeKind.Utc);

        BookedSession At(Location location, DateTime startUtc) => new()
        {
            Id = Guid.NewGuid(),
            CompanyId = company.Id,
            LocationId = location.Id,
            ExternalSource = "JustStepOnline",
            Name = "Open play",
            StartUtc = startUtc,
            EndUtc = start.AddHours(5)
        };

        ctx.BookedSessions.AddRange(At(here, start), At(here, start.AddHours(1)), At(there, start));
        await ctx.SaveChangesAsync();

        ctx.BookedSessions.Add(At(here, start));
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => ctx.SaveChangesAsync());
    }
}
