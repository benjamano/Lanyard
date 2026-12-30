using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO.Clients;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Clients;

[TestClass]
public class KioskSignInLogServiceTests
{
    private sealed class Tenant(int companyId) : ITenantProvider
    {
        public bool IsSystem => false;
        public int? CompanyId => companyId;
    }

    // As an Admin of the kiosk's company, unless told otherwise.
    internal static KioskSignInLogService Service(KioskSignInFixture f, bool isAdmin = true, int? companyId = null, bool isSystem = false)
    {
        int company = companyId ?? f.Company.Id;
        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(f.Options, new Tenant(company)));
        Mock<ISecurityService> security = new();
        security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(isAdmin);

        return new KioskSignInLogService(f.Sessions, SchedulingTestHelpers.GetFactory(f.Options), factory.Object,
            new KioskSelfTestServiceTests.TestTenant(company, isSystem), security.Object, f.Clock, NullLogger<KioskSignInLogService>.Instance);
    }

    private static async Task<KioskSignInLog> LogAsync(KioskSignInFixture f, int take = 50)
    {
        Lanyard.Infrastructure.DTO.Result<KioskSignInLog> result = await Service(f).GetAsync(f.KioskId, take);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    [TestMethod]
    public async Task WhatWasDone_IsListedWithWhoDidIt_OrNobody_NewestFirst()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSignInLogService log = Service(f);

        await log.RecordAsync(page.Screen, f.Company.Id, null, "Played Briefing");
        f.Wait(page, TimeSpan.FromSeconds(10));
        KioskSession amy = await f.SignInAsync(page, f.Amy);
        await log.RecordAsync(page.Screen, f.Company.Id, amy.SignInId, "Paused the music");
        await f.Sessions.SignOutAsync(page);
        await f.EndedRecordAsync(amy.SignInId);

        KioskSignInLog view = await LogAsync(f);

        CollectionAssert.AreEqual(
            new[] { "Signed out", "Paused the music", "Signed in with PIN", "Played Briefing" },
            view.Recent.Select(x => x.What).ToArray());
        CollectionAssert.AreEqual(new[] { amy.DisplayName, amy.DisplayName, amy.DisplayName, null }, view.Recent.Select(x => x.Name).ToArray());
        Assert.IsEmpty(view.SignedIn);
        Assert.IsFalse(view.HasMore);

        view = await LogAsync(f, take: 2);
        Assert.HasCount(2, view.Recent);
        Assert.IsTrue(view.HasMore);
    }

    [TestMethod]
    public async Task TheSameAgain_IsWrittenOnce_OnlyWhenAsked_ByTheSamePerson_AndForAWhile()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSignInLogService log = Service(f);
        KioskSession amy = await f.SignInAsync(page, f.Amy);

        Task Volume(Guid? signIn, bool merge = true) => log.RecordAsync(page.Screen, f.Company.Id, signIn, "Changed the volume", merge);
        async Task<int> CountAsync()
        {
            await using ApplicationDbContext ctx = new(f.Options);
            return await ctx.KioskActivities.CountAsync();
        }

        await Volume(amy.SignInId);
        await Volume(amy.SignInId);
        Assert.AreEqual(1, await CountAsync());

        await Volume(null);
        Assert.AreEqual(2, await CountAsync(), "Nobody signed in isn't Amy.");

        await Volume(null, merge: false);
        Assert.AreEqual(3, await CountAsync());

        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(5);
        await Volume(null);
        Assert.AreEqual(4, await CountAsync());
    }

    [TestMethod]
    public async Task OnePersonTakingOver_IsListedAfterTheOtherIsSignedOut()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession amy = await f.SignInAsync(page, f.Amy);
        f.Wait(page, TimeSpan.FromSeconds(10));
        await f.SignInAsync(page, f.Ben);
        await f.EndedRecordAsync(amy.SignInId);

        CollectionAssert.AreEqual(
            new[] { "Signed in with PIN", "Signed out, somebody else signed in", "Signed in with PIN" },
            (await LogAsync(f)).Recent.Select(x => x.What).ToArray());
    }

    [TestMethod]
    public async Task OlderEntries_ArePagedThrough_WithNoneMissedOrTwice()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskScreenKey screen = new(f.KioskId, 0);
        KioskSignInLogService log = Service(f);

        // Three at a time share a moment, so a page can end in the middle of one.
        for (int i = 0; i < 30; i++)
        {
            await log.RecordAsync(screen, f.Company.Id, null, $"Did {i}");

            if (i % 3 == 2)
            {
                f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
            }
        }

        KioskSignInLog view = await LogAsync(f, take: 7);

        for (int pages = 0; view.HasMore && pages < 20; pages++)
        {
            view = view.WithOlder((await log.GetAsync(f.KioskId, 7, view.Recent[^1].AtUtc)).Data!);
        }

        Assert.IsFalse(view.HasMore);
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 30).Select(x => $"Did {x}").ToArray(), view.Recent.Select(x => x.What).ToArray());
    }

    [TestMethod]
    public void Refreshing_KeepsOlderEntries_UnlessSomeInBetweenCouldBeMissing()
    {
        static KioskSignInLog Log(bool hasMore, params int[] ids) =>
            new([], [.. ids.Select(x => new KioskLogEntry($"{x}", DateTime.UnixEpoch.AddMinutes(x), 0, null, $"Did {x}"))], hasMore);
        static string Ids(KioskSignInLog log) => string.Join(",", log.Recent.Select(x => x.Id));

        KioskSignInLog listed = Log(false, 5, 4, 3, 2, 1);
        KioskSignInLog refreshed = listed.WithNewest(Log(true, 6, 5, 4));

        Assert.AreEqual("6,5,4,3,2,1", Ids(refreshed));
        Assert.IsFalse(refreshed.HasMore, "All the older ones are already listed.");

        refreshed = listed.WithNewest(Log(true, 9, 8, 7));
        Assert.AreEqual("9,8,7", Ids(refreshed), "6 would be missing.");
        Assert.IsTrue(refreshed.HasMore);
    }

    [TestMethod]
    public async Task ALongDescription_IsCutToFit()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        await Service(f).RecordAsync(new KioskScreenKey(f.KioskId, 0), f.Company.Id, null, new string('x', 500));

        Assert.AreEqual(KioskActivity.WhatMaxLength, (await LogAsync(f)).Recent.Single().What.Length);
    }

    [TestMethod]
    public async Task AnAdmin_SignsSomebodyOut_ButOnlyThatSignIn()
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession amy = await f.SignInAsync(page, f.Amy);
        Assert.AreEqual(amy.SignInId, (await LogAsync(f)).SignedIn.Single().SignInId);

        KioskSession ben = await f.SignInAsync(page, f.Ben);

        // The page still showed Amy when it was pressed.
        Assert.IsTrue((await Service(f).SignOutAsync(f.KioskId, amy.SignInId)).IsSuccess);
        Assert.AreEqual(ben.SignInId, f.Sessions.Current(page)?.SignInId);

        Assert.IsTrue((await Service(f).SignOutAsync(f.KioskId, ben.SignInId)).IsSuccess);
        Assert.IsNull(f.Sessions.Current(page));
        Assert.AreEqual(KioskSignInEndReason.SignedOutByAdmin, (await f.EndedRecordAsync(ben.SignInId)).EndReason);
        Assert.IsEmpty((await LogAsync(f)).SignedIn);
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    public async Task OnlyAnAdminOfTheKiosksCompany_SeesOrSignsOut(bool isAdmin, bool isSystem, bool otherCompany)
    {
        KioskSignInFixture f = await KioskSignInFixture.CreateAsync();
        KioskPage page = f.Page();
        KioskSession amy = await f.SignInAsync(page, f.Amy);
        KioskSignInLogService service = Service(f, isAdmin, otherCompany ? f.Company.Id + 1 : null, isSystem);

        Assert.IsFalse((await service.GetAsync(f.KioskId)).IsSuccess);
        Assert.IsFalse((await service.SignOutAsync(f.KioskId, amy.SignInId)).IsSuccess);
        Assert.IsNotNull(f.Sessions.Current(page));
    }
}
