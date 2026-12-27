using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

// Announcements, feedback, notifications, alerts, What's on and Insights.
[TestClass]
public class AgentEverydayToolsTests : AgentWorkTestBase
{
    [TestMethod]
    public async Task Announcements_ArePostedByThoseAllowed_AndReadByStaff()
    {
        await TurnOnAsync(CompanyFeature.Announcements);
        (_, int otherLocation) = await AddOtherCompanyAsync();
        (_, McpClient poster) = await SignInAsync("newsposter", "Staff", "CanPostAnnouncements");
        await using McpClient _p = poster;
        (_, McpClient staff) = await SignInAsync("newsstaff", "Staff");
        await using McpClient _s = staff;

        Guid id = Id((await CallAsync(poster, "lanyard_announcements_post", new { title = "Party food", body = "New menu", sendToStaff = false, locationId = Ipswich })).GetProperty("announcement"));
        JsonElement marked = (await CallAsync(poster, "lanyard_announcements_update", new { announcementId = id, showOnCustomerScreens = true })).GetProperty("announcement");
        Assert.IsTrue(marked.GetProperty("showOnCustomerScreens").GetBoolean());
        JsonElement renamed = (await CallAsync(poster, "lanyard_announcements_update", new { announcementId = id, title = "Party menu" })).GetProperty("announcement");
        Assert.IsTrue(renamed.GetProperty("showOnCustomerScreens").GetBoolean(), "Left alone unless it's passed.");
        JsonElement seen = Items(await CallAsync(staff, "lanyard_announcements_current"), "announcements").Single();
        Assert.AreEqual("Party menu", seen.GetProperty("title").GetString());
        StringAssert.Contains(seen.GetProperty("body").GetString(), "New menu");

        await AssertNoToolsAsync(staff, "lanyard_announcements_post", "lanyard_announcements_delete");
        await RefusalAsync(staff, "lanyard_announcements_delete", new { announcementId = id });
        await RefusalAsync(poster, "lanyard_announcements_post", new { title = "Hi", body = "Hi", sendToStaff = false, locationId = otherLocation });
        await CallAsync(poster, "lanyard_announcements_delete", new { announcementId = id });
        Assert.AreEqual(0, Items(await CallAsync(staff, "lanyard_announcements_current"), "announcements").Length);
    }

    [TestMethod]
    public async Task Feedback_IsSentByAnyone_AndReadOnlyByThePlatformAdmin()
    {
        (_, McpClient admin) = await SignInAsync("feedadmin", "Admin");
        await using McpClient _a = admin;
        await CallAsync(admin, "lanyard_feedback_send", new { thumbsUp = true, comment = "Works well" });
        await RefusalAsync(admin, "lanyard_feedback_inbox");

        (_, McpClient platform) = await SignInAsync("feedplatform", "Admin", LanyardRoles.PlatformAdmin);
        await using McpClient _p = platform;
        StringAssert.Contains((await CallAsync(platform, "lanyard_feedback_inbox")).GetRawText(), "Works well");
    }

    [TestMethod]
    public async Task Notifications_AreYourOwn_AndNeverShowWhereTheyreSent()
    {
        (string userId, McpClient staff) = await SignInAsync("pushstaff", "Staff");
        await using McpClient _s = staff;
        string colleague = await AddUserAsync("pushcolleague", "Staff");
        UserPushSubscription theirs = new() { DeviceLabel = "Phone", UserId = colleague, Endpoint = "https://push.example.com/secret-theirs", P256dh = "k", Auth = "a" };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.PushSubscriptions.AddRange(theirs, new() { DeviceLabel = "Laptop", UserId = userId, Endpoint = "https://push.example.com/secret-mine", P256dh = "k", Auth = "a" });
            await ctx.SaveChangesAsync();
        });

        JsonElement settings = await CallAsync(staff, "lanyard_notifications_settings");
        Assert.IsFalse(settings.GetRawText().Contains("push.example.com"));
        await RefusalAsync(staff, "lanyard_notifications_remove_device", new { deviceId = theirs.Id });
        await RefusalAsync(staff, "lanyard_notifications_staff_devices", new { userId = colleague });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(2, await ctx.PushSubscriptions.CountAsync()));
    }

    [TestMethod]
    public async Task ManagerPages_AreRefusedToStaff_AndToOtherLocations()
    {
        await TurnOnAsync(CompanyFeature.Insights);
        (_, McpClient staff) = await SignInAsync("opsstaff", "Staff");
        await using McpClient _s = staff;
        await RefusalAsync(staff, "lanyard_whats_on", new { from = "2027-07-10" });
        await RefusalAsync(staff, "lanyard_insights_report");

        (_, McpClient manager) = await SignInAsync("opsmanager", "Manager");
        await using McpClient _m = manager;
        await CallAsync(manager, "lanyard_whats_on", new { from = "2027-07-10" });
        await RefusalAsync(manager, "lanyard_whats_on", new { from = "2027-07-10", locationId = Wisbech });
        await RefusalAsync(manager, "lanyard_insights_report", new { locationId = Wisbech });
        await RefusalAsync(manager, "lanyard_alerts_open", new { locationId = Wisbech });
    }

    [TestMethod]
    public async Task OtherCompaniesAlerts_CantBeDealtWith()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        OperationsAlert theirs = new() { CompanyId = company, LocationId = location, Title = "Theirs", DedupKey = "x" };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.OperationsAlerts.Add(theirs);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient admin) = await SignInAsync("alertadmin", "Admin");
        await using McpClient _a = admin;
        Assert.IsFalse((await CallAsync(admin, "lanyard_alerts_open")).GetRawText().Contains("Theirs"));
        await RefusalAsync(admin, "lanyard_alerts_acknowledge", new { alertId = theirs.Id });
        await RefusalAsync(admin, "lanyard_alerts_resolve", new { alertId = theirs.Id });
    }
}
