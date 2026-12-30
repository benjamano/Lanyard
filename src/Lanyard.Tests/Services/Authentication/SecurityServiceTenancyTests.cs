using System.Security.Claims;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Demo;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Onboarding;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Application.Services.Training;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Authentication;

// Users aren't company-filtered rows, so SecurityService is what keeps one company's Admin (the
// public demo company's included) away from another company's accounts.
[TestClass]
public class SecurityServiceTenancyTests
{
    private const int CompanyA = 1;
    private const int CompanyB = 2;
    private const int LocationA = 10;
    private const int LocationB = 20;

    private sealed class TestTenant(int companyId) : ITenantContext
    {
        public bool IsSystem => false;
        public int? CompanyId => companyId;
        public bool IsPlatformAdmin => false;
        public int? ManageableCompanyId => companyId;
        public bool CanManageCompany(int id) => id == companyId;
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://test.lanyard.local/", "https://test.lanyard.local/");
    }

    private sealed record Fixture(DbContextOptions<ApplicationDbContext> Options, UserManager<UserProfile> UserManager, UserProfile CallerB, UserProfile StaffB, UserProfile AdminA, IServiceProvider Provider);

    private static async Task<Fixture> SeedAsync()
    {
        DbContextOptions<ApplicationDbContext> options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        ServiceCollection services = new();
        services.AddSingleton(options);
        services.AddScoped(sp => new ApplicationDbContext(sp.GetRequiredService<DbContextOptions<ApplicationDbContext>>()));
        services.AddDataProtection();
        services.AddLogging();
        services.AddIdentityCore<UserProfile>(o => o.Password.RequireNonAlphanumeric = false)
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();
        ServiceProvider provider = services.BuildServiceProvider();
        UserManager<UserProfile> userManager = provider.GetRequiredService<UserManager<UserProfile>>();

        UserProfile callerB = new() { Id = "caller-b", UserName = "callerb", FirstName = "Demo", LastName = "Admin" };
        UserProfile staffB = new() { Id = "staff-b", UserName = "staffb", FirstName = "Demo", LastName = "Staff" };
        UserProfile adminA = new() { Id = "admin-a", UserName = "admina", FirstName = "Real", LastName = "Admin" };

        foreach (UserProfile user in new[] { callerB, staffB, adminA })
        {
            Assert.IsTrue((await userManager.CreateAsync(user, "Original-Pw1")).Succeeded);
        }

        await using ApplicationDbContext ctx = new(options);
        ctx.Companies.AddRange(new Company { Id = CompanyA, Name = "Play2Day" }, new Company { Id = CompanyB, Name = "Demo Co" });
        ctx.Locations.AddRange(
            new Location { Id = LocationA, CompanyId = CompanyA, Name = "Ipswich", IsActive = true },
            new Location { Id = LocationB, CompanyId = CompanyB, Name = "Demo Town", IsActive = true });
        ctx.UserLocationMemberships.AddRange(
            new UserLocationMembership { UserId = callerB.Id, LocationId = LocationB },
            new UserLocationMembership { UserId = staffB.Id, LocationId = LocationB },
            new UserLocationMembership { UserId = adminA.Id, LocationId = LocationA });
        await ctx.SaveChangesAsync();

        return new Fixture(options, userManager, callerB, staffB, adminA, provider);
    }

    // Signed in as callerB, an Admin of company B.
    private static SecurityService ServiceFor(Fixture f, bool isDemoSession = false)
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, f.CallerB.Id), new Claim(ClaimTypes.Role, "Admin")], "Test"));
        Mock<AuthenticationStateProvider> auth = new();
        auth.Setup(x => x.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(principal));

        Mock<IDbContextFactory<ApplicationDbContext>> factory = new();
        factory.Setup(x => x.CreateDbContext()).Returns(() => new ApplicationDbContext(f.Options));
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new ApplicationDbContext(f.Options));

        // As CompanyLocationService would answer for company B: only its own location.
        Mock<ICompanyLocationService> companyLocations = new();
        companyLocations.Setup(x => x.GetLocationsAsync(It.IsAny<int?>()))
            .ReturnsAsync(Result<List<Location>>.Ok([new Location { Id = LocationB, CompanyId = CompanyB, Name = "Demo Town" }]));

        return new SecurityService(
            auth.Object,
            new CurrentUserAccessor(auth.Object),
            factory.Object,
            f.UserManager,
            new Mock<ICourseAssignmentService>().Object,
            new Mock<ICourseService>().Object,
            NullLogger<SecurityService>.Instance,
            new TestNavigationManager(),
            new Mock<IEmailService>().Object,
            companyLocations.Object,
            Options.Create(new EmailOptions()),
            new Mock<IOnboardingService>().Object,
            new TestTenant(CompanyB),
            DemoGuardFor(isDemoSession));
    }

    private static IDemoGuard DemoGuardFor(bool isDemoSession)
    {
        Mock<IDemoGuard> guard = new();
        guard.Setup(x => x.IsDemoSessionAsync()).ReturnsAsync(isDemoSession);
        return guard.Object;
    }

    // Everyone in the public demo shares the same accounts, so nobody may change a password or
    // turn on two-factor sign-in there - it would lock the next visitor out.
    [TestMethod]
    public async Task InTheDemo_PasswordsAndTwoFactorCantBeChanged()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f, isDemoSession: true);

        Assert.IsFalse((await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1")).IsSuccess);
        Assert.IsFalse((await service.SendSetPasswordLinkAsync(f.StaffB.Id)).IsSuccess);
        Assert.IsFalse((await service.EnableEmailTwoFactorAsync()).IsSuccess);
        Assert.IsFalse((await service.BeginAuthenticatorEnrollmentAsync()).IsSuccess);

        UserProfile caller = (await f.UserManager.FindByIdAsync(f.CallerB.Id))!;
        Assert.IsTrue(await f.UserManager.CheckPasswordAsync(caller, "Original-Pw1"));
    }

    [TestMethod]
    public async Task TheDemoLoginAccounts_CantBeDeletedOrUnlockedByVisitors()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f, isDemoSession: true);

        Assert.IsFalse((await service.DeleteUserAsync(DemoAccounts.AdminUserId)).IsSuccess);
        Assert.IsFalse((await service.UnlockUserAsync(DemoAccounts.ManagerUserId)).IsSuccess);
    }

    [TestMethod]
    public async Task UserLists_OnlyContainTheCallersCompany()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        CollectionAssert.AreEquivalent(new[] { "caller-b", "staff-b" }, (await service.GetActiveUsersAsync()).Select(x => x.Id).ToArray());
        CollectionAssert.AreEquivalent(new[] { "caller-b", "staff-b" }, (await service.GetAllUsersAsync()).Select(x => x.Id).ToArray());
    }

    [TestMethod]
    public async Task AnotherCompanysUser_CannotBeLoadedById()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        Assert.IsFalse((await service.GetUserByIdAsync(f.AdminA.Id)).IsSuccess);
        Assert.IsTrue((await service.GetUserByIdAsync(f.StaffB.Id)).IsSuccess);
    }

    [TestMethod]
    public async Task AnotherCompanysUsersPassword_CannotBeChanged()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        Assert.IsFalse((await service.ChangePasswordAsync(f.AdminA.Id, "Hijacked-Pw1")).IsSuccess);

        UserProfile adminA = (await f.UserManager.FindByIdAsync(f.AdminA.Id))!;
        Assert.IsTrue(await f.UserManager.CheckPasswordAsync(adminA, "Original-Pw1"));
    }

    [TestMethod]
    public async Task OwnPasswordAndOwnCompanysStaff_CanStillBeChanged()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        Assert.IsTrue((await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Original-Pw1")).IsSuccess);
        Assert.IsTrue((await service.ChangePasswordAsync(f.StaffB.Id, "New-Staff-Pw1")).IsSuccess);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Not-My-Pw1")]
    public async Task OwnPassword_WithoutTheCurrentOne_IsRefusedAndCounted(string? currentPassword)
    {
        Fixture f = await SeedAsync();

        Result<bool> result = await ServiceFor(f).ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", currentPassword);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("Your current password is incorrect", result.Error);
        await AssertSignInStateAsync(f, f.CallerB.Id, "Original-Pw1", failedAttempts: 1);
    }

    [TestMethod]
    public async Task OwnPassword_AfterFiveWrongOnes_IsLockedEvenForTheRightOne()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual("Your current password is incorrect", (await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Not-My-Pw1")).Error);
        }

        StringAssert.Contains((await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Not-My-Pw1")).Error, "locked");
        Result<bool> unlock = await service.UnlockUserAsync(f.CallerB.Id);
        Assert.IsFalse(unlock.IsSuccess, "Unlocking yourself would allow five more tries");
        StringAssert.Contains(unlock.Error, "another administrator", "Only an Admin can unlock an Admin");

        Result<bool> right = await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Original-Pw1");

        Assert.IsFalse(right.IsSuccess);
        StringAssert.Contains(right.Error, "locked");
        await AssertSignInStateAsync(f, f.CallerB.Id, "Original-Pw1", failedAttempts: 0, lockedOut: true);
    }

    // A page left open keeps its own copy of the user, so another tab's change must not stop a
    // wrong password from counting, or the old password from being refused.
    [TestMethod]
    public async Task OwnPassword_ChangedInAnotherTab_IsCheckedAgainstTheSavedOne()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);
        Assert.IsNotNull(await f.UserManager.FindByIdAsync(f.CallerB.Id));

        using (IServiceScope scope = f.Provider.CreateScope())
        {
            UserManager<UserProfile> otherTab = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
            UserProfile caller = (await otherTab.FindByIdAsync(f.CallerB.Id))!;
            Assert.IsTrue((await otherTab.ChangePasswordAsync(caller, "Original-Pw1", "Other-Tab-Pw1")).Succeeded);
        }

        Result<bool> old = await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Original-Pw1");

        Assert.AreEqual("Your current password is incorrect", old.Error);
        await AssertSignInStateAsync(f, f.CallerB.Id, "Other-Tab-Pw1", failedAttempts: 1);
        Result<bool> current = await service.ChangePasswordAsync(f.CallerB.Id, "New-Own-Pw1", "Other-Tab-Pw1");
        Assert.IsTrue(current.IsSuccess, current.Error);
        await AssertSignInStateAsync(f, f.CallerB.Id, "New-Own-Pw1", failedAttempts: 0);
    }

    // The manager's page has already loaded them, then they do something from their own phone.
    [TestMethod]
    public async Task SomeoneChangedSinceThePageLoaded_CanStillBeUnlockedAndGivenAPassword()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);
        Assert.IsNotNull(await f.UserManager.FindByIdAsync(f.StaffB.Id));

        await FailSignInsAsync(f, f.StaffB.Id, 5);
        Result<bool> unlocked = await service.UnlockUserAsync(f.StaffB.Id);

        Assert.IsTrue(unlocked.IsSuccess, unlocked.Error);
        await AssertSignInStateAsync(f, f.StaffB.Id, "Original-Pw1", failedAttempts: 0);

        await FailSignInsAsync(f, f.StaffB.Id, 1);
        Result<bool> changed = await service.ChangePasswordAsync(f.StaffB.Id, "New-Staff-Pw1");

        Assert.IsTrue(changed.IsSuccess, changed.Error);
        await AssertSignInStateAsync(f, f.StaffB.Id, "New-Staff-Pw1", failedAttempts: 1);
    }

    private static async Task FailSignInsAsync(Fixture f, string userId, int times)
    {
        using IServiceScope scope = f.Provider.CreateScope();
        UserManager<UserProfile> users = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile user = (await users.FindByIdAsync(userId))!;

        for (int i = 0; i < times; i++)
        {
            Assert.IsTrue((await users.AccessFailedAsync(user)).Succeeded);
        }
    }

    [TestMethod]
    public async Task OwnPassword_WhenTheNewOneIsRefused_StaysTheSame()
    {
        Fixture f = await SeedAsync();

        Result<bool> result = await ServiceFor(f).ChangePasswordAsync(f.CallerB.Id, "short", "Original-Pw1");

        Assert.IsFalse(result.IsSuccess);
        await AssertSignInStateAsync(f, f.CallerB.Id, "Original-Pw1", failedAttempts: 0);
    }

    [TestMethod]
    public async Task OwnAccountWithNoPasswordYet_CanBeGivenOne()
    {
        Fixture f = await SeedAsync();
        UserProfile caller = (await f.UserManager.FindByIdAsync(f.CallerB.Id))!;
        Assert.IsTrue((await f.UserManager.RemovePasswordAsync(caller)).Succeeded);

        Assert.IsTrue((await ServiceFor(f).ChangePasswordAsync(f.CallerB.Id, "First-Pw1")).IsSuccess);

        await AssertSignInStateAsync(f, f.CallerB.Id, "First-Pw1", failedAttempts: 0);
    }

    // Read through a separate scope, so it's what the next sign-in would find.
    private static async Task AssertSignInStateAsync(Fixture f, string userId, string password, int failedAttempts, bool lockedOut = false)
    {
        using IServiceScope scope = f.Provider.CreateScope();
        UserManager<UserProfile> users = scope.ServiceProvider.GetRequiredService<UserManager<UserProfile>>();
        UserProfile user = (await users.FindByIdAsync(userId))!;

        Assert.IsTrue(await users.CheckPasswordAsync(user, password), "The saved password isn't the expected one");
        Assert.AreEqual(failedAttempts, user.AccessFailedCount);
        Assert.AreEqual(lockedOut, await users.IsLockedOutAsync(user));
    }

    // The Manage page loads (and caches) the profile, the user changes their password or turns on
    // 2FA, then saves their details from that earlier copy. The save must not put the old
    // password hash back or switch 2FA off again.
    [TestMethod]
    public async Task SavingDetailsFromAnEarlierCopy_KeepsANewerPasswordAndTwoFactor()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        UserProfile stale = (await service.GetCurrentUserProfileAsync()).Data!;

        Assert.IsTrue((await service.ChangePasswordAsync(f.CallerB.Id, "Brand-New-Pw1", "Original-Pw1")).IsSuccess);
        UserProfile tracked = (await f.UserManager.FindByIdAsync(f.CallerB.Id))!;
        await f.UserManager.SetTwoFactorEnabledAsync(tracked, true);

        stale.FirstName = "Renamed";
        Assert.IsTrue((await service.UpdateUserProfileAsync(stale)).IsSuccess);

        await using ApplicationDbContext ctx = new(f.Options);
        UserProfile saved = await ctx.Users.AsNoTracking().SingleAsync(x => x.Id == f.CallerB.Id);

        Assert.AreEqual("Renamed", saved.FirstName);
        Assert.IsTrue(saved.TwoFactorEnabled);
        Assert.AreEqual(tracked.PasswordHash, saved.PasswordHash);
        Assert.AreEqual(tracked.SecurityStamp, saved.SecurityStamp);
    }

    // Sign-in by email and password reset find people by the normalised address.
    [TestMethod]
    public async Task ChangingTheEmailAddress_UpdatesTheOneSignInLooksUp()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        UserProfile mine = (await service.GetCurrentUserProfileAsync()).Data!;
        mine.Email = "new.address@example.com";

        Assert.IsTrue((await service.UpdateUserProfileAsync(mine)).IsSuccess);

        await using ApplicationDbContext ctx = new(f.Options);
        UserProfile saved = await ctx.Users.AsNoTracking().SingleAsync(x => x.Id == f.CallerB.Id);

        Assert.AreEqual("new.address@example.com", saved.Email);
        Assert.AreEqual("NEW.ADDRESS@EXAMPLE.COM", saved.NormalizedEmail);
    }

    [TestMethod]
    public async Task ADemoLoginAccount_IsNotChanged_AndTheSaveSaysSo()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        UserProfile demo = new() { Id = DemoAccounts.StaffUserId, UserName = "demostaff", FirstName = "Sam", LastName = "Demo" };
        Assert.IsTrue((await f.UserManager.CreateAsync(demo, "Original-Pw1")).Succeeded);

        Result<bool> update = await service.UpdateUserProfileAsync(new UserProfile { Id = demo.Id, UserName = "demostaff", FirstName = "Changed", LastName = "Demo" });

        Assert.IsFalse(update.IsSuccess);
        StringAssert.Contains(update.Error, "demo");

        await using ApplicationDbContext ctx = new(f.Options);
        Assert.AreEqual("Sam", (await ctx.Users.AsNoTracking().SingleAsync(x => x.Id == demo.Id)).FirstName);
    }

    [TestMethod]
    public async Task AnotherCompanysUser_CannotBeEditedDeletedOrUnlocked()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        Result<bool> update = await service.UpdateUserProfileAsync(new UserProfile { Id = f.AdminA.Id, UserName = "admina", FirstName = "Hacked", LastName = "Admin" });
        Assert.IsFalse(update.IsSuccess, "A refused save must say so, not look like it worked.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(update.Error));
        Assert.IsFalse((await service.DeleteUserAsync(f.AdminA.Id)).IsSuccess);
        Assert.IsFalse((await service.UnlockUserAsync(f.AdminA.Id)).IsSuccess);

        await using ApplicationDbContext ctx = new(f.Options);
        UserProfile adminA = await ctx.Users.SingleAsync(x => x.Id == f.AdminA.Id);
        Assert.AreEqual("Real", adminA.FirstName);
    }

    [TestMethod]
    public async Task NewUsers_CannotBeCreatedInAnotherCompanysLocation()
    {
        Fixture f = await SeedAsync();
        SecurityService service = ServiceFor(f);

        Result<UserCreationResult> result = await service.CreateUserAsync(
            new UserProfile { FirstName = "Sneaky", LastName = "Hire", Email = "sneaky@example.com" }, [LocationA]);

        Assert.IsFalse(result.IsSuccess);

        await using ApplicationDbContext ctx = new(f.Options);
        Assert.IsFalse(await ctx.Users.AnyAsync(x => x.FirstName == "Sneaky"));
    }
}
