using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// The company filter, translated to SQL. CompanyTenancyTests covers the rules on InMemory; this
// checks the filters still hold once Postgres runs them: the per-query tenant parameter, the
// fail-closed -1, and child tables filtered through their parent's navigation (a join).
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresTenancyFilterTests
{
    private sealed class SignedInTenant(int? companyId) : ITenantProvider
    {
        public bool IsSystem => false;
        public int? CompanyId => companyId;
    }

    private sealed record Seeded(int CompanyA, int CompanyB);

    private static async Task<Seeded> SeedAsync(PostgresTestDatabase db)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        DateTime now = DateTime.UtcNow;

        Company a = new() { Name = "Company A", IsActive = true, CreateDate = now, UpdateDate = now };
        Company b = new() { Name = "Company B", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Companies.AddRange(a, b);
        await ctx.SaveChangesAsync();

        Song songA = new() { Id = Guid.NewGuid(), Name = "A song", AlbumName = "A", FilePath = "a.mp3", CompanyId = a.Id, CreateDate = now };
        Song songB = new() { Id = Guid.NewGuid(), Name = "B song", AlbumName = "B", FilePath = "b.mp3", CompanyId = b.Id, CreateDate = now };
        Playlist playlistA = new() { Id = Guid.NewGuid(), Name = "A list", CompanyId = a.Id, CreateDate = now };
        Playlist playlistB = new() { Id = Guid.NewGuid(), Name = "B list", CompanyId = b.Id, CreateDate = now };

        ctx.Songs.AddRange(songA, songB);
        ctx.Playlists.AddRange(playlistA, playlistB);
        ctx.PlaylistSongMembers.AddRange(
            new PlaylistSongMember { SongId = songA.Id, PlaylistId = playlistA.Id, Position = 0, CreateDate = now },
            new PlaylistSongMember { SongId = songB.Id, PlaylistId = playlistB.Id, Position = 0, CreateDate = now });
        await ctx.SaveChangesAsync();

        return new Seeded(a.Id, b.Id);
    }

    [TestMethod]
    public async Task SignedInCaller_SeesOnlyTheirCompany_InRootAndChildTables()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded seeded = await SeedAsync(db);

        await using ApplicationDbContext ctx = new(db.Options, new SignedInTenant(seeded.CompanyB));

        CollectionAssert.AreEqual(new[] { "B song" }, await ctx.Songs.Select(x => x.Name).ToListAsync());
        CollectionAssert.AreEqual(new[] { "B list" }, await ctx.Playlists.Select(x => x.Name).ToListAsync());

        // PlaylistSongMember has no CompanyId; its filter goes through Playlist.
        List<Guid> memberSongs = await ctx.PlaylistSongMembers.Select(x => x.SongId).ToListAsync();
        Assert.HasCount(1, memberSongs);
        Assert.AreEqual(await ctx.Songs.Select(x => x.Id).SingleAsync(), memberSongs[0]);
    }

    [TestMethod]
    public async Task OneModel_ServesEveryTenant_TheFilterIsAParameterNotBakedIn()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded seeded = await SeedAsync(db);

        // EF compiles and caches the query once. If the company id were captured as a constant,
        // the second tenant would get the first tenant's rows back.
        foreach ((int company, string expected) in new[] { (seeded.CompanyA, "A song"), (seeded.CompanyB, "B song"), (seeded.CompanyA, "A song") })
        {
            await using ApplicationDbContext ctx = new(db.Options, new SignedInTenant(company));
            Assert.AreEqual(expected, await ctx.Songs.Select(x => x.Name).SingleAsync());
        }
    }

    [TestMethod]
    public async Task SignedInCallerWithNoCompany_SeesNothing()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await SeedAsync(db);

        await using ApplicationDbContext ctx = new(db.Options, new SignedInTenant(null));

        Assert.AreEqual(0, await ctx.Songs.CountAsync());
        Assert.AreEqual(0, await ctx.PlaylistSongMembers.CountAsync());
    }

    [TestMethod]
    public async Task SystemCaller_SeesEveryCompany_AndIgnoreQueryFiltersStillWorks()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Seeded seeded = await SeedAsync(db);

        await using (ApplicationDbContext system = new(db.Options, FixedTenantProvider.System))
        {
            Assert.AreEqual(2, await system.Songs.CountAsync());
            Assert.AreEqual(2, await system.PlaylistSongMembers.CountAsync());
        }

        await using ApplicationDbContext signedIn = new(db.Options, new SignedInTenant(seeded.CompanyA));
        Assert.AreEqual(2, await signedIn.Songs.IgnoreQueryFilters().CountAsync());
    }
}
