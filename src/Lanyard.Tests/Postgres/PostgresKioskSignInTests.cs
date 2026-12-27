using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Clients;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresKioskSignInTests
{
    [TestMethod]
    public async Task ManySignInsAtOnce_LeaveOneOpenPerScreen()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync(db.Options);
        KioskPage page = f.Page();

        Result<KioskSession>[] results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            f.Sessions.StartAsync(page, f.Token, i % 2 == 0 ? f.Amy.Id : f.Ben.Id, KioskSignInMethod.Pin)));

        Assert.IsTrue(results.All(x => x.IsSuccess), string.Join("; ", results.Select(x => x.Error)));

        List<KioskSignIn> records = await f.RecordsAsync();
        Assert.HasCount(10, records);
        Assert.AreEqual(f.Sessions.Current(page)?.SignInId, records.Single(x => x.EndedAtUtc == null).Id);
    }

    [TestMethod]
    public async Task ASecondOpenRowForAScreen_IsRefusedByTheDatabase()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync(db.Options);
        await f.SignInAsync(f.Page(), f.Amy);

        KioskSignIn Row(int display) => new()
        {
            Id = Guid.NewGuid(), CompanyId = f.Company.Id, ClientId = f.KioskId, DisplayIndex = display, UserId = f.Ben.Id, StartedAtUtc = f.Clock.UtcNow
        };

        await f.ChangeAsync(ctx => { ctx.KioskSignIns.Add(Row(1)); return Task.CompletedTask; });
        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => f.ChangeAsync(ctx => { ctx.KioskSignIns.Add(Row(0)); return Task.CompletedTask; }));
    }

    [TestMethod]
    public async Task Purge_RemovesOnlyRecordsOlderThanNinetyDays()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync(db.Options);
        await f.SignInAsync(f.Page(), f.Amy);

        KioskSessionHostedService service = new(f.Sessions, SchedulingTestHelpers.GetFactory(db.Options),
            Options.Create(new KioskSignInOptions()), f.Clock, NullLogger<KioskSessionHostedService>.Instance);

        Assert.AreEqual(0, await service.PurgeAsync(f.Clock.UtcNow.AddDays(90), CancellationToken.None));
        Assert.AreEqual(1, await service.PurgeAsync(f.Clock.UtcNow.AddDays(90).AddSeconds(1), CancellationToken.None));
        Assert.IsEmpty(await f.RecordsAsync());
    }

    // What a kiosk and screen that were there before the migration get: no sign-in.
    [TestMethod]
    public async Task ExistingRows_GetSignInOff()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        await using ApplicationDbContext ctx = db.CreateContext();

        List<string> defaults = await ctx.Database.SqlQueryRaw<string>(
            """
            SELECT column_name || '=' || column_default AS "Value" FROM information_schema.columns
            WHERE (table_name = 'Clients' AND column_name LIKE 'SignIn%')
               OR (table_name = 'ClientProjectionSettings' AND column_name IN ('SignInMode', 'HasInput'))
            ORDER BY column_name
            """).ToListAsync();

        CollectionAssert.AreEqual(new[] { "HasInput=true", "SignInEnabled=false", "SignInIdleMinutes=2", "SignInMode=0", "SignInWithPin=true", "SignInWithQr=false" }, defaults);
    }
}
