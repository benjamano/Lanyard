using Lanyard.Tests.Services.OperationsAlerts;
using System.Security.Cryptography;
using System.Text;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Gdpr;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Models;
using Lanyard.Infrastructure.Models.Dmx;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Gdpr;

[TestClass]
public class GdprServiceTests
{
    private static DbContextOptions<ApplicationDbContext> GetInMemoryOptions()
    {
        return new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
    }

    // Mirrors SecurityServiceTests.BuildUserManager - a real Identity DI container is needed so
    // UserManager.DeleteAsync/CreateAsync work against the InMemory provider.
    private static UserManager<UserProfile> BuildUserManager(DbContextOptions<ApplicationDbContext> options)
    {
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
        return provider.GetRequiredService<UserManager<UserProfile>>();
    }

    private static Mock<ISecurityService> BuildSecurityServiceMock(bool isAdmin, UserProfile performingAdmin)
    {
        Mock<ISecurityService> mock = new();
        mock.Setup(s => s.IsCurrentUserInRoleAsync("Admin")).ReturnsAsync(isAdmin);
        mock.Setup(s => s.GetCurrentUserProfileAsync()).ReturnsAsync(Result<UserProfile>.Ok(performingAdmin));
        // Every target is in the admin's company here; the company check itself lives in SecurityService.
        mock.Setup(s => s.GetUserByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => Result<UserProfile>.Ok(new UserProfile { Id = id }));
        return mock;
    }

    private static GdprService BuildService(
        DbContextOptions<ApplicationDbContext> options,
        UserManager<UserProfile> userManager,
        Mock<ISecurityService> securityServiceMock)
    {
        // The admin's contexts are company 1's, as in the app (the cross-company write guard is
        // on); the whole-account steps get unfiltered system contexts.
        Mock<ITenantProvider> adminsCompany = new();
        adminsCompany.SetupGet(x => x.IsSystem).Returns(false);
        adminsCompany.SetupGet(x => x.CompanyId).Returns(1);

        Mock<IDbContextFactory<ApplicationDbContext>> factoryMock = new();
        factoryMock.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options, adminsCompany.Object));

        Mock<ISystemDbContextFactory> systemFactory = new();
        systemFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options));

        // A real FileService on the Development (local disk) path, so erasure can be checked
        // down to the stored bytes.
        Mock<IWebHostEnvironment> environment = new();
        environment.SetupGet(x => x.EnvironmentName).Returns(Environments.Development);
        FileService fileService = new(factoryMock.Object, Mock.Of<ICurrentUserAccessor>(), Mock.Of<ISongAnalysisQueue>(), environment.Object);

        return new GdprService(factoryMock.Object, systemFactory.Object, userManager, securityServiceMock.Object, fileService, NullLogger<GdprService>.Instance);
    }

    private static async Task<UserProfile> SeedUserAsync(
        UserManager<UserProfile> userManager, string firstName = "Jane", string lastName = "Doe", string? email = "jane@example.com")
    {
        UserProfile user = new()
        {
            Id = Guid.NewGuid().ToString(),
            UserName = email ?? Guid.NewGuid().ToString(),
            Email = email,
            FirstName = firstName,
            LastName = lastName
        };

        IdentityResult result = await userManager.CreateAsync(user);
        Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Description)));

        return user;
    }

    [TestMethod]
    public async Task EraseUserDataAsync_NonAdmin_Fails()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: false, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsFalse(result.IsSuccess);
        Assert.Contains("administrator", result.Error!);
        Assert.IsNotNull(await userManager.FindByIdAsync(target.Id));
    }

    [TestMethod]
    public async Task EraseUserDataAsync_PlaceholderAccount_Fails()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(ApplicationDbContext.SystemDeletedUserPlaceholderId);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_Admin_WritesAuditRecordAndDeletesAccount()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext ctx = new(options);
        UserErasureRecord? record = await ctx.UserErasureRecords.FirstOrDefaultAsync(x => x.ErasedUserId == target.Id);

        Assert.IsNotNull(record);
        Assert.AreEqual(admin.Id, record.PerformedByUserId);
        Assert.AreEqual(admin.GetName(), record.PerformedByUserName);

        string expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.NormalizedEmail!.ToUpperInvariant())));
        Assert.AreEqual(expectedHash, record.ErasedEmailHash);

        Assert.IsNull(await userManager.FindByIdAsync(target.Id));
    }

    [TestMethod]
    public async Task EraseUserDataAsync_DownstreamFailure_AuditRecordSurvives_AccountNotDeleted()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);

        // First CreateDbContextAsync call is the audit write, which must succeed and commit; the
        // second is the first destructive step (staff documents), forced to fail here to prove the audit row (and the
        // still-intact account) survive a partial failure - the whole point of writing it first.
        Mock<IDbContextFactory<ApplicationDbContext>> factoryMock = new();
        factoryMock.SetupSequence(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ApplicationDbContext(options))
            .ThrowsAsync(new InvalidOperationException("simulated downstream failure"));

        GdprService service = new(factoryMock.Object, Mock.Of<ISystemDbContextFactory>(), userManager, securityServiceMock.Object, Mock.Of<IFileService>(), NullLogger<GdprService>.Instance);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsFalse(result.IsSuccess);

        await using ApplicationDbContext ctx = new(options);
        UserErasureRecord? record = await ctx.UserErasureRecords.FirstOrDefaultAsync(x => x.ErasedUserId == target.Id);
        Assert.IsNotNull(record);

        Assert.IsNotNull(await userManager.FindByIdAsync(target.Id));
    }

    [TestMethod]
    public async Task EraseUserDataAsync_AnonymizesNullableAttributionFKs_KeepsParentRows()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid playlistId = Guid.NewGuid();
        Guid courseId = Guid.NewGuid();
        Guid assignmentId = Guid.NewGuid();
        Guid announcementId = Guid.NewGuid();
        Guid voicePresetId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.VoicePresets.Add(new VoicePreset
            {
                Id = voicePresetId,
                Name = "Arena announcer",
                VoiceId = "piper-vctk-p254",
                CreatedByUserId = target.Id,
                CreateDate = DateTime.UtcNow
            });

            ctx.Playlists.Add(new Playlist
            {
                Id = playlistId,
                Name = "Test Playlist",
                CreateByUserId = target.Id,
                DeleteByUserId = target.Id,
                CreateDate = DateTime.UtcNow,
                DeleteDate = DateTime.UtcNow
            });

            ctx.Announcements.Add(new Announcement
            {
                Id = announcementId,
                Title = "Fire drill",
                Body = "Thursday at 10am.",
                LocationId = null,
                CreatedByUserId = target.Id,
                CreateDate = DateTime.UtcNow,
                IsActive = true
            });

            ctx.Courses.Add(new Course { Id = courseId, Name = "Induction", IsActive = true });

            ctx.CourseAssignments.Add(new CourseAssignment
            {
                Id = assignmentId,
                CourseId = courseId,
                UserId = admin.Id,
                AssignedByUserId = target.Id,
                AssignedDate = DateTime.UtcNow,
                IsActive = true
            });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Playlist? playlist = await verifyCtx.Playlists.FindAsync(playlistId);
        Assert.IsNotNull(playlist);
        Assert.IsNull(playlist.CreateByUserId);
        Assert.IsNull(playlist.DeleteByUserId);

        CourseAssignment? assignment = await verifyCtx.CourseAssignments.FindAsync(assignmentId);
        Assert.IsNotNull(assignment);
        Assert.IsNull(assignment.AssignedByUserId);

        // The announcement itself is kept - only the attribution is scrubbed. Missing this left a
        // NO ACTION FK pointing at the deleted user, failing the whole erase with a Postgres 23503.
        Announcement? announcement = await verifyCtx.Announcements.FindAsync(announcementId);
        Assert.IsNotNull(announcement);
        Assert.IsNull(announcement.CreatedByUserId);
        Assert.AreEqual("Fire drill", announcement.Title);

        VoicePreset? voicePreset = await verifyCtx.VoicePresets.FindAsync(voicePresetId);
        Assert.IsNotNull(voicePreset);
        Assert.IsNull(voicePreset.CreatedByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_ClearsWhoRanAKioskSelfTest_KeepsTheResult()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid runId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.ClientSelfTestRuns.Add(new ClientSelfTestRun
            {
                Id = runId,
                ClientId = Guid.NewGuid(),
                RequestedByUserId = target.Id,
                RequestedAtUtc = DateTime.UtcNow,
                Status = Lanyard.Shared.Enum.ClientSelfTestStatus.Completed
            });

            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await BuildService(options, userManager, BuildSecurityServiceMock(isAdmin: true, admin)).EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);
        ClientSelfTestRun? run = await verifyCtx.ClientSelfTestRuns.FindAsync(runId);
        Assert.IsNotNull(run);
        Assert.IsNull(run.RequestedByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_DeletesTheirKioskSignIns_KeepsOtherPeoples()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.KioskSignIns.AddRange(new[] { admin, target }.Select(x => new KioskSignIn
            {
                Id = Guid.NewGuid(), ClientId = Guid.NewGuid(), UserId = x.Id, StartedAtUtc = DateTime.UtcNow
            }));

            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await BuildService(options, userManager, BuildSecurityServiceMock(isAdmin: true, admin)).EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);
        Assert.AreEqual(admin.Id, (await verifyCtx.KioskSignIns.SingleAsync()).UserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_DeletesAlertsAboutThePerson_KeepsAlertsTheyHandledWithoutTheirName()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        OperationsAlert aboutThem = await OperationsAlertTestSupport.SeedAlertAsync(options, 1, null, "missed-clock-in:1", subjectUserId: target.Id);
        OperationsAlert handled = await OperationsAlertTestSupport.SeedAlertAsync(options, 1, null, "kiosk-offline:1", OperationsAlertStatus.Resolved, resolvedAt: DateTime.UtcNow);
        OperationsAlert someoneElse = await OperationsAlertTestSupport.SeedAlertAsync(options, 1, null, "missed-clock-in:2", subjectUserId: admin.Id);

        await using (ApplicationDbContext ctx = new(options))
        {
            OperationsAlert tracked = await ctx.OperationsAlerts.SingleAsync(x => x.Id == handled.Id);
            tracked.AcknowledgedByUserId = target.Id;
            tracked.ResolvedByUserId = target.Id;
            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await BuildService(options, userManager, BuildSecurityServiceMock(isAdmin: true, admin)).EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);
        Assert.IsNull(await verifyCtx.OperationsAlerts.FindAsync(aboutThem.Id));
        Assert.IsNotNull(await verifyCtx.OperationsAlerts.FindAsync(someoneElse.Id));

        OperationsAlert? kept = await verifyCtx.OperationsAlerts.FindAsync(handled.Id);
        Assert.IsNotNull(kept);
        Assert.IsNull(kept.AcknowledgedByUserId);
        Assert.IsNull(kept.ResolvedByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RepointsNonNullableAttributionFKs_ToPlaceholder_KeepsParentRows()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            await ctx.SaveChangesAsync();
        }

        Guid sceneId = Guid.NewGuid();
        string roleId = Guid.NewGuid().ToString();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.DmxScenes.Add(new DmxScene
            {
                Id = sceneId,
                ClientId = Guid.NewGuid(),
                Name = "Test Scene",
                CreateByUserId = target.Id,
                CreateDate = DateTime.UtcNow
            });

            ctx.Roles.Add(new ApplicationRole
            {
                Id = roleId,
                Name = "TestRole",
                NormalizedName = "TESTROLE",
                ConcurrencyStamp = Guid.NewGuid().ToString(),
                CreatedByUserId = target.Id,
                CreateDate = DateTime.UtcNow,
                IsActive = true
            });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        DmxScene? scene = await verifyCtx.DmxScenes.FindAsync(sceneId);
        Assert.IsNotNull(scene);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, scene.CreateByUserId);

        ApplicationRole? role = await verifyCtx.Roles.FindAsync(roleId);
        Assert.IsNotNull(role);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, role.CreatedByUserId);
    }

    // A venue's lighting rig outlives whoever set it up: the keys would otherwise delete the
    // fixtures they created (cascade), or refuse the delete for ones they last edited. Every
    // company's, since the whole account goes.
    [TestMethod]
    public async Task EraseUserDataAsync_KeepsDmxFixtures_WithoutTheirName_InEveryCompany()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid created = Guid.NewGuid();
        Guid edited = Guid.NewGuid();
        Guid untouched = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            ctx.DmxFixtures.AddRange(
                new DmxFixture { Id = created, CompanyId = 1, ClientId = Guid.NewGuid(), Name = "Moving head", CreateByUserId = target.Id, CreateDate = DateTime.UtcNow },
                new DmxFixture { Id = edited, CompanyId = 2, ClientId = Guid.NewGuid(), Name = "Wash", CreateByUserId = admin.Id, UpdateByUserId = target.Id, CreateDate = DateTime.UtcNow },
                new DmxFixture { Id = untouched, CompanyId = 1, ClientId = Guid.NewGuid(), Name = "Strobe", CreateByUserId = admin.Id, UpdateByUserId = admin.Id, CreateDate = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        Result<bool> result = await BuildService(options, userManager, BuildSecurityServiceMock(isAdmin: true, admin)).EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);
        Dictionary<Guid, DmxFixture> fixtures = await verifyCtx.DmxFixtures.IgnoreQueryFilters().ToDictionaryAsync(x => x.Id);

        Assert.AreEqual(3, fixtures.Count);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, fixtures[created].CreateByUserId);
        Assert.AreEqual(admin.Id, fixtures[edited].CreateByUserId);
        Assert.IsNull(fixtures[edited].UpdateByUserId);
        Assert.AreEqual(admin.Id, fixtures[untouched].UpdateByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RemovesOwnedRecords()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid courseId = Guid.NewGuid();
        Guid assignmentId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            Company company = new() { Name = "Play2Day", IsActive = true };
            ctx.Companies.Add(company);
            await ctx.SaveChangesAsync();

            Location location = new() { CompanyId = company.Id, Name = "Ipswich", IsActive = true };
            ctx.Locations.Add(location);
            await ctx.SaveChangesAsync();

            ctx.Courses.Add(new Course { Id = courseId, Name = "Induction", IsActive = true });

            ctx.CourseAssignments.Add(new CourseAssignment
            {
                Id = assignmentId,
                CourseId = courseId,
                UserId = target.Id,
                AssignedDate = DateTime.UtcNow,
                IsActive = true
            });

            ctx.UserLocationMemberships.Add(new UserLocationMembership
            {
                UserId = target.Id,
                LocationId = location.Id,
                CreateDate = DateTime.UtcNow
            });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Assert.IsFalse(await verifyCtx.CourseAssignments.AnyAsync(x => x.Id == assignmentId));
        Assert.IsFalse(await verifyCtx.UserLocationMemberships.AnyAsync(x => x.UserId == target.Id));
    }

    [TestMethod]
    public async Task EraseUserDataAsync_ScrubsFileAndFolderAttributionStrings()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid fileId = Guid.NewGuid();
        Guid folderId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.FileMetadata.Add(new FileMetadata
            {
                Id = fileId,
                FileName = "test.mp3",
                FilePath = "/uploads/test.mp3",
                UploadedBy = target.Id
            });

            ctx.Folders.Add(new Folder
            {
                Id = folderId,
                Name = "Test Folder",
                CreatedBy = target.Id
            });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        FileMetadata? file = await verifyCtx.FileMetadata.FindAsync(fileId);
        Assert.IsNotNull(file);
        Assert.IsNull(file.UploadedBy);

        Folder? folder = await verifyCtx.Folders.FindAsync(folderId);
        Assert.IsNotNull(folder);
        Assert.IsNull(folder.CreatedBy);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_AlreadyErasedUser_FailsCleanly()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> firstResult = await service.EraseUserDataAsync(target.Id);
        Assert.IsTrue(firstResult.IsSuccess, firstResult.Error);

        // Retrying against an already-erased user must fail cleanly (not throw) - the same
        // safety property that makes retrying after a genuine partial failure sound.
        Result<bool> secondResult = await service.EraseUserDataAsync(target.Id);
        Assert.IsFalse(secondResult.IsSuccess);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RetainsPastShiftsUnderPlaceholderAndCancelsFutureOnes()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid pastId = Guid.NewGuid();
        Guid futureId = Guid.NewGuid();
        Guid createdByTargetId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });

            ctx.Shifts.Add(new Shift { Id = pastId, LocationId = 1, UserId = target.Id, CreateByUserId = admin.Id, StartUtc = DateTime.UtcNow.AddDays(-7), EndUtc = DateTime.UtcNow.AddDays(-7).AddHours(8), PublishedDateUtc = DateTime.UtcNow.AddDays(-10) });
            ctx.Shifts.Add(new Shift { Id = futureId, LocationId = 1, UserId = target.Id, CreateByUserId = admin.Id, StartUtc = DateTime.UtcNow.AddDays(7), EndUtc = DateTime.UtcNow.AddDays(7).AddHours(8), PublishedDateUtc = DateTime.UtcNow.AddDays(-1) });
            ctx.Shifts.Add(new Shift { Id = createdByTargetId, LocationId = 1, UserId = admin.Id, CreateByUserId = target.Id, PublishedByUserId = target.Id, StartUtc = DateTime.UtcNow.AddDays(3), EndUtc = DateTime.UtcNow.AddDays(3).AddHours(4) });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Shift past = await verifyCtx.Shifts.SingleAsync(x => x.Id == pastId);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, past.UserId);
        Assert.IsTrue(past.IsActive);

        Shift future = await verifyCtx.Shifts.SingleAsync(x => x.Id == futureId);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, future.UserId);
        Assert.IsFalse(future.IsActive);
        Assert.IsFalse(future.RemovalPending);

        Shift attributed = await verifyCtx.Shifts.SingleAsync(x => x.Id == createdByTargetId);
        Assert.AreEqual(admin.Id, attributed.UserId);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, attributed.CreateByUserId);
        Assert.IsNull(attributed.PublishedByUserId);
    }
    [TestMethod]
    public async Task EraseUserDataAsync_RemovesOwnTimeOffAndClearsTheirNameFromOthersDecisions()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid typeId = Guid.NewGuid();
        Guid ownRequestId = Guid.NewGuid();
        Guid decidedByTargetId = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            ctx.TimeOffTypes.Add(new TimeOffType { Id = typeId, CompanyId = 1, Name = "Paid holiday" });

            ctx.TimeOffRequests.Add(new TimeOffRequest { Id = ownRequestId, UserId = target.Id, TimeOffTypeId = typeId, LocationId = 1, StartDate = new DateOnly(2026, 10, 1), EndDate = new DateOnly(2026, 10, 1), Hours = 8 });
            ctx.TimeOffRequests.Add(new TimeOffRequest { Id = decidedByTargetId, UserId = admin.Id, TimeOffTypeId = typeId, LocationId = 1, StartDate = new DateOnly(2026, 10, 2), EndDate = new DateOnly(2026, 10, 2), Hours = 8, Status = TimeOffStatus.Approved, DecidedByUserId = target.Id });
            ctx.TimeOffAllowances.Add(new TimeOffAllowance { Id = Guid.NewGuid(), CompanyId = 1, TimeOffTypeId = typeId, UserId = target.Id, AllowanceHours = 100 });
            ctx.TimeOffAllowances.Add(new TimeOffAllowance { Id = Guid.NewGuid(), CompanyId = 1, TimeOffTypeId = typeId, AllowanceHours = 224, UpdatedByUserId = target.Id });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Assert.IsFalse(await verifyCtx.TimeOffRequests.AnyAsync(x => x.Id == ownRequestId));
        Assert.IsNull((await verifyCtx.TimeOffRequests.SingleAsync(x => x.Id == decidedByTargetId)).DecidedByUserId);
        Assert.IsFalse(await verifyCtx.TimeOffAllowances.AnyAsync(x => x.UserId == target.Id));
        Assert.IsNull((await verifyCtx.TimeOffAllowances.SingleAsync()).UpdatedByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RemovesOwnAvailabilityAndClearsTheirNameFromOthers()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid setForAdmin = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            ctx.StaffAvailabilities.Add(new StaffAvailability { Id = Guid.NewGuid(), CompanyId = 1, UserId = target.Id, DayOfWeek = DayOfWeek.Tuesday, StartTime = new TimeOnly(17, 0), EndTime = new TimeOnly(23, 0) });
            ctx.StaffAvailabilities.Add(new StaffAvailability { Id = Guid.NewGuid(), CompanyId = 2, UserId = target.Id, DayOfWeek = DayOfWeek.Sunday, IsActive = false });
            ctx.StaffAvailabilities.Add(new StaffAvailability { Id = setForAdmin, CompanyId = 1, UserId = admin.Id, DayOfWeek = DayOfWeek.Monday, UpdatedByUserId = target.Id });

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Assert.IsFalse(await verifyCtx.StaffAvailabilities.IgnoreQueryFilters().AnyAsync(x => x.UserId == target.Id));
        Assert.IsNull((await verifyCtx.StaffAvailabilities.SingleAsync(x => x.Id == setForAdmin)).UpdatedByUserId);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RemovesTheirDateOfBirthAndClearsTheirNameFromOthers()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);

        Guid setByTarget = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.Add(new UserProfile { Id = ApplicationDbContext.SystemDeletedUserPlaceholderId, UserName = "deleted-user" });
            ctx.YoungWorkerStatuses.Add(new YoungWorkerStatus { Id = Guid.NewGuid(), CompanyId = 1, UserId = target.Id, DateOfBirth = new DateOnly(2010, 3, 1), UpdatedByUserId = admin.Id });
            ctx.YoungWorkerStatuses.Add(new YoungWorkerStatus { Id = Guid.NewGuid(), CompanyId = 2, UserId = target.Id, DateOfBirth = new DateOnly(2010, 3, 1) });
            ctx.YoungWorkerStatuses.Add(new YoungWorkerStatus { Id = setByTarget, CompanyId = 1, UserId = admin.Id, DateOfBirth = new DateOnly(2010, 3, 1), UpdatedByUserId = target.Id });
            ctx.BookingImportPartyTypes.Add(new BookingImportPartyType { Id = Guid.NewGuid(), CompanyId = 2, LocationId = 1, PartyType = "Exclusive Hire", UpdatedByUserId = target.Id });
            PartyBookingRequest request = new() { PartyBookingId = Guid.NewGuid(), CompanyId = 2 };
            request.MarkRead(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), target.Id);
            ctx.PartyBookingRequests.Add(request);

            await ctx.SaveChangesAsync();
        }

        Mock<ISecurityService> securityServiceMock = BuildSecurityServiceMock(isAdmin: true, admin);
        GdprService service = BuildService(options, userManager, securityServiceMock);

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext verifyCtx = new(options);

        Assert.IsFalse(await verifyCtx.YoungWorkerStatuses.IgnoreQueryFilters().AnyAsync(x => x.UserId == target.Id));
        YoungWorkerStatus kept = await verifyCtx.YoungWorkerStatuses.IgnoreQueryFilters().SingleAsync(x => x.Id == setByTarget);
        Assert.IsNull(kept.UpdatedByUserId);
        Assert.AreEqual(new DateOnly(2010, 3, 1), kept.DateOfBirth);
        Assert.IsNull((await verifyCtx.BookingImportPartyTypes.IgnoreQueryFilters().SingleAsync()).UpdatedByUserId);
        PartyBookingRequest read = await verifyCtx.PartyBookingRequests.IgnoreQueryFilters().SingleAsync();
        Assert.IsNull(read.ReadByUserId);
        Assert.IsNotNull(read.ReadUtc);
    }

    [TestMethod]
    public async Task EraseUserDataAsync_RemovesTheirStaffDocuments_RowsFilesAndBytes()
    {
        DbContextOptions<ApplicationDbContext> options = GetInMemoryOptions();
        UserManager<UserProfile> userManager = BuildUserManager(options);

        UserProfile admin = await SeedUserAsync(userManager, "Ada", "Min", "admin@example.com");
        UserProfile target = await SeedUserAsync(userManager);
        UserProfile colleague = await SeedUserAsync(userManager, "Col", "League", "colleague@example.com");

        StaffDocumentType type = new() { Id = Guid.NewGuid(), CompanyId = 1, Name = "Passport", IsActive = true };
        FileMetadata activeFile = NewStoredFile(restricted: true);
        FileMetadata replacedFile = NewStoredFile(restricted: true);
        FileMetadata legacyFile = NewStoredFile(restricted: false);
        FileMetadata colleaguesFile = NewStoredFile(restricted: true);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.StaffDocumentTypes.Add(type);
            ctx.FileMetadata.AddRange(activeFile, replacedFile, legacyFile, colleaguesFile);
            ctx.StaffDocuments.AddRange(
                NewDocument(target.Id, type.Id, activeFile.Id, isActive: true, uploadedBy: admin.Id),
                NewDocument(target.Id, type.Id, replacedFile.Id, isActive: false, uploadedBy: admin.Id),
                NewDocument(target.Id, type.Id, legacyFile.Id, isActive: true, uploadedBy: admin.Id),
                // Uploaded by the person being erased, for someone else: stays, with the name taken off.
                NewDocument(colleague.Id, type.Id, colleaguesFile.Id, isActive: true, uploadedBy: target.Id));
            await ctx.SaveChangesAsync();
        }

        GdprService service = BuildService(options, userManager, BuildSecurityServiceMock(isAdmin: true, admin));

        Result<bool> result = await service.EraseUserDataAsync(target.Id);

        Assert.IsTrue(result.IsSuccess, result.Error);

        await using ApplicationDbContext check = new(options);
        Assert.IsFalse(await check.StaffDocuments.AnyAsync(x => x.UserId == target.Id));

        foreach (FileMetadata erased in new[] { activeFile, replacedFile, legacyFile })
        {
            Assert.IsFalse(await check.FileMetadata.AnyAsync(x => x.Id == erased.Id), $"{erased.FileName} row left behind");
            Assert.IsFalse(File.Exists(erased.FilePath), $"{erased.FileName} bytes left behind");
        }

        StaffDocument kept = await check.StaffDocuments.SingleAsync(x => x.UserId == colleague.Id);
        Assert.AreEqual(ApplicationDbContext.SystemDeletedUserPlaceholderId, kept.UploadedByUserId);
        Assert.IsTrue(File.Exists(colleaguesFile.FilePath));
        File.Delete(colleaguesFile.FilePath);
    }

    private static FileMetadata NewStoredFile(bool restricted)
    {
        string path = Path.GetTempFileName();
        File.WriteAllBytes(path, [1, 2, 3]);

        return new FileMetadata
        {
            Id = Guid.NewGuid(),
            FileName = Path.GetFileName(path),
            FilePath = path,
            FileSize = 3,
            ContentType = "application/pdf",
            UploadedAt = DateTime.UtcNow,
            IsActive = true,
            IsRestricted = restricted
        };
    }

    private static StaffDocument NewDocument(string userId, Guid typeId, Guid fileId, bool isActive, string uploadedBy) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        StaffDocumentTypeId = typeId,
        FileMetadataId = fileId,
        UploadedDate = DateTime.UtcNow,
        UploadedByUserId = uploadedBy,
        IsActive = isActive
    };
}
