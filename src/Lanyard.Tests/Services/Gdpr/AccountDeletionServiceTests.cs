using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Gdpr;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Gdpr;

// "Delete my account": the person asks, an Admin in their company approves (the GDPR erase) or
// declines. Nothing is erased on the person's say-so alone.
[TestClass]
public class AccountDeletionServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Mock<ISecurityService> _security = null!;
    private Mock<ITenantContext> _tenant = null!;
    private Mock<IGdprService> _gdpr = null!;
    private Mock<IOperationsAlertWriter> _alerts = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Users.Add(new UserProfile { Id = "amy", UserName = "amy", FirstName = "Amy", LastName = "Pond" });
            await ctx.SaveChangesAsync();
        }

        _security = new Mock<ISecurityService>();
        _security.Setup(x => x.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok("amy"));
        _security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(false);
        _security.Setup(x => x.GetUserByIdAsync("amy")).ReturnsAsync(Result<UserProfile>.Ok(new UserProfile { Id = "amy" }));

        _tenant = new Mock<ITenantContext>();
        _tenant.Setup(x => x.CompanyId).Returns(1);

        _gdpr = new Mock<IGdprService>();
        _gdpr.Setup(x => x.EraseUserDataAsync("amy")).ReturnsAsync(Result<bool>.Ok(true));

        _alerts = new Mock<IOperationsAlertWriter>();
        _alerts.Setup(x => x.RaiseAsync(It.IsAny<OperationsAlertRaise>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<OperationsAlertRaiseOutcome>.Ok(OperationsAlertRaiseOutcome.Created));
        _alerts.Setup(x => x.ResolveAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<bool>.Ok(true));
    }

    private AccountDeletionService Service(TestClock? clock = null) => new(
        SchedulingTestHelpers.GetFactory(_options), _security.Object, _tenant.Object, _gdpr.Object, _alerts.Object,
        clock ?? new TestClock(Now), NullLogger<AccountDeletionService>.Instance);

    private async Task<DateTime?> RequestedAsync()
    {
        await using ApplicationDbContext ctx = new(_options);
        return (await ctx.Users.SingleAsync(x => x.Id == "amy")).AccountDeletionRequestedUtc;
    }

    private void AsAdmin() => _security.Setup(x => x.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(true);

    // Another person signed in (an Admin acting on Amy's request).
    private void SignedInAs(string userId) => _security.Setup(x => x.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok(userId));

    [TestMethod]
    public async Task Request_SavesTheDate_AndRaisesACompanyWideAlertForAdmins()
    {
        Result<DateTime> result = await Service().RequestAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(Now, await RequestedAsync());
        _alerts.Verify(x => x.RaiseAsync(It.Is<OperationsAlertRaise>(r =>
            r.CompanyId == 1
            && r.LocationId == null
            && r.Type == OperationsAlertType.AccountDeletionRequested
            && r.DedupKey == "account-deletion:amy"
            && r.LinkUrl == "/manage/users/amy"
            && r.Title.Contains("Amy Pond")), It.IsAny<CancellationToken>()), Times.Once);
        _gdpr.Verify(x => x.EraseUserDataAsync(It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task Request_DemoAccount_IsAllowed_ButCanNeverBeErasedThroughIt()
    {
        // App Review signs in with the demo, so the feature has to work there; the GDPR erase is what
        // protects the demo accounts (it refuses DemoAccounts.LoginUserIds).
        string demoStaff = Lanyard.Application.Services.Demo.DemoAccounts.StaffUserId;
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Users.Add(new UserProfile { Id = demoStaff, UserName = "demo-staff", FirstName = "Demo", LastName = "Staff" });
            await ctx.SaveChangesAsync();
        }
        _security.Setup(x => x.GetCurrentUserIdAsync()).ReturnsAsync(Result<string>.Ok(demoStaff));

        Result<DateTime> result = await Service().RequestAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    [TestMethod]
    public async Task Request_Twice_KeepsTheFirstDate()
    {
        TestClock clock = new(Now);
        await Service(clock).RequestAsync();
        clock.Advance(TimeSpan.FromDays(2));

        Result<DateTime> again = await Service(clock).RequestAsync();

        Assert.AreEqual(Now, again.Data);
        Assert.AreEqual(Now, await RequestedAsync());
    }

    [TestMethod]
    public async Task Request_WithoutACompany_IsRefused()
    {
        _tenant.Setup(x => x.CompanyId).Returns((int?)null);

        Result<DateTime> result = await Service().RequestAsync();

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(await RequestedAsync());
    }

    [TestMethod]
    public async Task Cancel_ClearsTheRequest_AndResolvesTheAlert()
    {
        await Service().RequestAsync();

        Result<bool> result = await Service().CancelAsync();

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNull(await RequestedAsync());
        _alerts.Verify(x => x.ResolveAsync(1, "account-deletion:amy", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task DeclineAndApprove_NotAnAdmin_AreRefused()
    {
        await Service().RequestAsync();

        Assert.IsFalse((await Service().DeclineAsync("amy")).IsSuccess);
        Assert.IsFalse((await Service().ApproveAsync("amy")).IsSuccess);
        Assert.IsNotNull(await RequestedAsync());
        _gdpr.Verify(x => x.EraseUserDataAsync(It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task Decline_Admin_ClearsWithoutErasing()
    {
        await Service().RequestAsync();
        AsAdmin();

        Result<bool> result = await Service().DeclineAsync("amy");

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsNull(await RequestedAsync());
        _gdpr.Verify(x => x.EraseUserDataAsync(It.IsAny<string>()), Times.Never);
        _alerts.Verify(x => x.ResolveAsync(1, "account-deletion:amy", "Declined", It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Approve_Admin_ErasesAndResolves()
    {
        await Service().RequestAsync();
        AsAdmin();
        SignedInAs("boss");

        Result<bool> result = await Service().ApproveAsync("amy");

        Assert.IsTrue(result.IsSuccess, result.Error);
        _gdpr.Verify(x => x.EraseUserDataAsync("amy"), Times.Once);
        _alerts.Verify(x => x.ResolveAsync(1, "account-deletion:amy", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Approve_EraseFails_LeavesTheAlertOpen()
    {
        await Service().RequestAsync();
        AsAdmin();
        SignedInAs("boss");
        _gdpr.Setup(x => x.EraseUserDataAsync("amy")).ReturnsAsync(Result<bool>.Fail("database down"));

        Result<bool> result = await Service().ApproveAsync("amy");

        Assert.IsFalse(result.IsSuccess);
        _alerts.Verify(x => x.ResolveAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    public async Task Request_NotifiesAdmins_ThroughTheAlert()
    {
        await Service().RequestAsync();

        _alerts.Verify(x => x.RaiseAsync(It.Is<OperationsAlertRaise>(r => r.NotifyTopic == NotificationTopic.AccountDeletionRequested),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task Approve_YourOwnRequest_NeedsAnotherAdmin()
    {
        await Service().RequestAsync();
        AsAdmin();

        Result<bool> result = await Service().ApproveAsync("amy");

        Assert.IsFalse(result.IsSuccess);
        _gdpr.Verify(x => x.EraseUserDataAsync(It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task Approve_SomeoneOutsideTheCompany_IsRefused()
    {
        AsAdmin();
        SignedInAs("boss");
        _security.Setup(x => x.GetUserByIdAsync("amy")).ReturnsAsync(Result<UserProfile>.Fail("User not found"));

        Result<bool> result = await Service().ApproveAsync("amy");

        Assert.IsFalse(result.IsSuccess);
        _gdpr.Verify(x => x.EraseUserDataAsync(It.IsAny<string>()), Times.Never);
    }
}
