using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.ErrorAlerts;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.ErrorAlerts;

[TestClass]
public class ErrorAlertHostedServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    private const string PlatformAdminId = "platform-admin";

    private sealed class Harness
    {
        public required ErrorAlertHostedService Alerts { get; init; }
        public required ErrorTally Tally { get; init; }
        public required ILogger Logger { get; init; }
        public required TestClock Clock { get; init; }
        public List<(string UserId, PushContent Content)> Sent { get; } = [];
        public bool DatabaseDown { get; set; }
        public PushSendSummary Summary { get; set; } = new(1, 1, 0);
        public bool LogErrorsWhileSending { get; set; }

        public void LogErrors(int count, string text = "Couldn't save Alex Smith's booking")
        {
            for (int i = 0; i < count; i++)
            {
                Logger.LogError(new InvalidOperationException(text), "{Text}", text);
            }
        }
    }

    private static async Task<Harness> BuildAsync(ErrorAlertOptions? settings = null)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Users.AddRange(new UserProfile { Id = PlatformAdminId, UserName = "ops" }, new UserProfile { Id = "company-admin", UserName = "boss" });
            ctx.Roles.AddRange(
                new ApplicationRole { Id = "pa", Name = LanyardRoles.PlatformAdmin, CreatedByUserId = PlatformAdminId, IsActive = true },
                new ApplicationRole { Id = "a", Name = "Admin", CreatedByUserId = PlatformAdminId, IsActive = true });
            ctx.UserRoles.AddRange(
                new IdentityUserRole<string> { UserId = PlatformAdminId, RoleId = "pa" },
                new IdentityUserRole<string> { UserId = PlatformAdminId, RoleId = "a" },
                new IdentityUserRole<string> { UserId = "company-admin", RoleId = "a" });
            await ctx.SaveChangesAsync();
        }

        Harness? harness = null;

        Mock<ISystemDbContextFactory> factory = new();
        factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => harness!.DatabaseDown ? throw new TimeoutException() : new ApplicationDbContext(options));

        Mock<IPushSender> sender = new();
        sender.Setup(x => x.IsConfigured).Returns(true);
        sender.Setup(x => x.SendToUserAsync(It.IsAny<string>(), It.IsAny<PushContent>(), null, It.IsAny<CancellationToken>()))
            .Returns(async (string userId, PushContent content, string? _, CancellationToken _) =>
            {
                await Task.Yield();
                harness!.Sent.Add((userId, content));

                if (harness.LogErrorsWhileSending)
                {
                    harness.LogErrors(100);
                }

                return harness.Summary;
            });

        ServiceProvider services = new ServiceCollection().AddSingleton(sender.Object).BuildServiceProvider();
        TestClock clock = new(Now);
        Microsoft.Extensions.Options.IOptions<ErrorAlertOptions> alertOptions =
            Microsoft.Extensions.Options.Options.Create(settings ?? new ErrorAlertOptions { Errors = 3, WindowMinutes = 5, QuietMinutes = 30 });
        ErrorTally tally = new(alertOptions, clock);
        ErrorTallyLoggerProvider provider = new(tally);

        // The service's own log goes to the tally too, as it does in the app.
        using ILoggerFactory loggers = LoggerFactory.Create(x => x.AddProvider(provider));

        harness = new Harness
        {
            Tally = tally,
            Clock = clock,
            Logger = provider.CreateLogger("Bookings"),
            Alerts = new ErrorAlertHostedService(tally, factory.Object, services.GetRequiredService<IServiceScopeFactory>(), alertOptions,
                Microsoft.Extensions.Options.Options.Create(new EmailOptions { PublicBaseUrl = "https://staging.example.com/" }),
                clock, loggers.CreateLogger<ErrorAlertHostedService>())
        };

        return harness;
    }

    [TestMethod]
    public async Task FewerErrorsThanTheSetting_SendNothing()
    {
        Harness harness = await BuildAsync();
        harness.LogErrors(2);

        Assert.IsFalse(await harness.Alerts.CheckAsync());
        Assert.IsEmpty(harness.Sent);
    }

    [TestMethod]
    public async Task EnoughErrors_TellPlatformAdminsOnly()
    {
        Harness harness = await BuildAsync();
        harness.LogErrors(3);

        Assert.IsTrue(await harness.Alerts.CheckAsync());
        CollectionAssert.AreEqual(new[] { PlatformAdminId }, harness.Sent.Select(x => x.UserId).ToArray());
    }

    [TestMethod]
    public async Task TheAlert_GivesTheNumberAndKind_AndNothingFromTheErrors()
    {
        Harness harness = await BuildAsync();
        harness.LogErrors(3);
        await harness.Alerts.CheckAsync();

        PushContent alert = harness.Sent.Single().Content;
        Assert.AreEqual("Errors on staging.example.com", alert.Title);
        Assert.AreEqual("3 errors in the last 5 minutes. Most common: InvalidOperationException.", alert.Body);
        Assert.IsFalse(alert.ToString().Contains("Alex", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task AfterAnAlert_NothingMoreIsSentUntilTheQuietPeriodIsOver()
    {
        Harness harness = await BuildAsync();
        harness.LogErrors(3);
        await harness.Alerts.CheckAsync();

        harness.Clock.Advance(TimeSpan.FromMinutes(29));
        harness.LogErrors(50);
        Assert.IsFalse(await harness.Alerts.CheckAsync());

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsTrue(await harness.Alerts.CheckAsync());
        Assert.HasCount(2, harness.Sent);
    }

    [TestMethod]
    public async Task ErrorsWhileSending_DoNotSetOffAnotherAlert()
    {
        Harness harness = await BuildAsync(new ErrorAlertOptions { Errors = 3, WindowMinutes = 60, QuietMinutes = 1 });
        harness.LogErrorsWhileSending = true;
        harness.LogErrors(3);
        await harness.Alerts.CheckAsync();

        Assert.AreEqual(3, harness.Tally.Read().Count);
    }

    // The database is often what broke, and it's needed to find who to tell.
    [TestMethod]
    public async Task IfNobodyCouldBeLookedUp_ItTriesAgain_AndItsOwnFailureIsNotCounted()
    {
        Harness harness = await BuildAsync();
        harness.LogErrors(3);
        harness.DatabaseDown = true;

        Assert.IsFalse(await harness.Alerts.CheckAsync());
        Assert.AreEqual(3, harness.Tally.Read().Count);

        harness.DatabaseDown = false;
        Assert.IsTrue(await harness.Alerts.CheckAsync());
        Assert.HasCount(1, harness.Sent);
    }

    // The sender answers (0, 0, 0) when the database fails while it looks up the devices.
    [TestMethod]
    [DataRow(0, DisplayName = "No devices were found")]
    [DataRow(1, DisplayName = "The phone couldn't be reached")]
    public async Task IfTheAlertReachedNobody_ItTriesAgain_WithoutWaitingOutTheQuietPeriod(int devices)
    {
        Harness harness = await BuildAsync();
        harness.Summary = new PushSendSummary(devices, 0, 0);
        harness.LogErrors(3);
        Assert.IsFalse(await harness.Alerts.CheckAsync());

        harness.Summary = new PushSendSummary(1, 1, 0);
        Assert.IsTrue(await harness.Alerts.CheckAsync());
        Assert.IsFalse(await harness.Alerts.CheckAsync());
        Assert.HasCount(2, harness.Sent);

        // Or trying again could make WebPushSender forget the phone.
        Assert.IsFalse(harness.Sent[0].Content.FailuresCountAgainstDevice);
    }
}
