using Lanyard.Application.Services.Health;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// The health check's query translates, and tells an empty database from one that's in use.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresSiteHealthTests
{
    private static SiteHealthService Service(PostgresTestDatabase db) => new(new SystemDbContextFactory(db.Options),
        Microsoft.Extensions.Options.Options.Create(new SiteHealthOptions { RequireRealCompany = true }), TimeProvider.System, NullLogger<SiteHealthService>.Instance);

    [TestMethod]
    public async Task OnlyACompanySomeoneWorksAt_IsHealthy()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Assert.IsFalse(await Service(db).IsHealthyAsync());

        DateTime now = DateTime.UtcNow;
        await using ApplicationDbContext ctx = db.CreateContext();
        UserProfile person = new() { Id = Guid.NewGuid().ToString(), UserName = "someone" };
        Company company = new() { Name = "Venue", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Users.Add(person);
        ctx.Companies.Add(company);
        await ctx.SaveChangesAsync();
        Location location = new() { CompanyId = company.Id, Name = "Here", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();
        Assert.IsFalse(await Service(db).IsHealthyAsync());

        ctx.UserLocationMemberships.Add(new UserLocationMembership { UserId = person.Id, LocationId = location.Id, CreateDate = now });
        await ctx.SaveChangesAsync();
        Assert.IsTrue(await Service(db).IsHealthyAsync());
    }
}
