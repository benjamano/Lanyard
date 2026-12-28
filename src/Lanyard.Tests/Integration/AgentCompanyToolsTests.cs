using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Application.Services.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentCompanyToolsTests : AgentStaffTestBase
{
    [TestMethod]
    public async Task Admin_ChangesTheirOwnCompanyOnly()
    {
        (_, McpClient admin) = await AdminAsync();
        await using McpClient _1 = admin;
        OtherCompany other = await AddOtherCompanyAsync();
        int own = ApplicationDbContext.SeedPlay2DayCompanyId;

        await CallAsync(admin, "lanyard_companies_update", new { themeColour = "#112233" });
        JsonElement changed = await CallAsync(admin, "lanyard_companies_update", new { seasonalTheme = "Off" });
        Assert.AreEqual("#112233", Value(changed, "themeColour"));
        Assert.AreEqual("Off", Value(changed, "seasonalTheme"));
        Assert.AreEqual(own, Items(await CallAsync(admin, "lanyard_companies_list")).Single().GetProperty("id").GetInt32());

        object[] hours = [new { day = "Friday", opens = "10:00", closes = "18:00" }];
        Assert.AreEqual(1, Items(await CallAsync(admin, "lanyard_opening_hours_set", new { hours, locationId = Wisbech })).Length);

        // The holiday week is its own: setting it leaves the usual one alone.
        object[] holidayHours = [new { day = "Friday", opens = "09:00", closes = "20:00" }, new { day = "Saturday", opens = "09:00", closes = "20:00" }];
        Assert.AreEqual(2, Items(await CallAsync(admin, "lanyard_opening_hours_set", new { hours = holidayHours, locationId = Wisbech, week = "Holiday" })).Length);
        Assert.AreEqual(1, Items(await CallAsync(admin, "lanyard_opening_hours_get", new { locationId = Wisbech })).Length);
        Assert.AreEqual(2, Items(await CallAsync(admin, "lanyard_opening_hours_get", new { locationId = Wisbech, week = "Holiday" })).Length);
        await RefusalAsync(admin, "lanyard_opening_hours_get", new { locationId = Wisbech, week = "Easter" });

        await RefusalAsync(admin, "lanyard_companies_update", new { name = "Taken", companyId = other.CompanyId });
        await RefusalAsync(admin, "lanyard_opening_hours_get", new { locationId = other.LocationId });
        await RefusalAsync(admin, "lanyard_opening_hours_set", new { hours, locationId = other.LocationId });
        await RefusalAsync(admin, "lanyard_locations_add", new { name = "Mine now", companyId = other.CompanyId });
        await RefusalAsync(admin, "lanyard_locations_close", new { locationId = other.LocationId });
        await RefusalAsync(admin, "lanyard_features_list", new { companyId = other.CompanyId });
        await RefusalAsync(admin, "lanyard_today_get", new { locationId = other.LocationId });

        // What Lanyard grants a company is for platform admins.
        await AssertNotOfferedAsync(admin, "lanyard_features_set", "lanyard_companies_add", "lanyard_demo_reset", "lanyard_roles_add");
        await RefusalAsync(admin, "lanyard_features_set", new { locationId = Wisbech, feature = "Chat", on = true });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual("Other Company", (await ctx.Companies.SingleAsync(x => x.Id == other.CompanyId)).Name));
    }

    [TestMethod]
    public async Task Manager_SetsUpTheWelcomeEmail_AtTheirOwnLocation()
    {
        await SetFeatureAsync(CompanyFeature.Onboarding, Ipswich, true);
        (_, McpClient manager) = await ManagerAsync();
        (_, McpClient files) = await SignInAsync("filesmanager", "Manager", "CanManageFiles");
        await using McpClient _1 = manager, _2 = files;
        Guid handbook = Guid.NewGuid(), passport = Guid.NewGuid();

        await WithDbAsync(async (ctx, _) =>
        {
            int companyId = ApplicationDbContext.SeedPlay2DayCompanyId;
            ctx.FileMetadata.AddRange(
                new FileMetadata { Id = handbook, CompanyId = companyId, FileName = "Handbook.pdf", FilePath = "/handbook.pdf" },
                new FileMetadata { Id = passport, CompanyId = companyId, FileName = "Passport.pdf", FilePath = "/passport.pdf", IsRestricted = true });
            await ctx.SaveChangesAsync();
        });

        // The location has none of its own yet, so its first change starts from the company's.
        await CallAsync(manager, "lanyard_onboarding_update", new { sendWelcomeEmail = true, subject = "Hello", bodyHtml = "<p>Welcome</p>" });
        JsonElement changed = await CallAsync(manager, "lanyard_onboarding_update", new { subject = "Welcome", locationId = Ipswich });
        Assert.AreEqual("<p>Welcome</p>", Value(changed, "bodyHtml"));
        Assert.AreEqual("True", Value(changed, "sendWelcomeEmail"));
        Assert.AreEqual("Welcome", Value(await CallAsync(manager, "lanyard_onboarding_preview"), "subject"));
        await RefusalAsync(manager, "lanyard_onboarding_update", new { subject = "Theirs", locationId = Wisbech });

        await RefusalAsync(manager, "lanyard_onboarding_attachments_add", new { fileId = handbook });
        await RefusalAsync(files, "lanyard_onboarding_attachments_add", new { fileId = passport });
        JsonElement attached = Items(await CallAsync(files, "lanyard_onboarding_attachments_add", new { fileId = handbook }), "attachments").Single();
        JsonElement after = await CallAsync(manager, "lanyard_onboarding_attachments_remove", new { attachmentId = attached.GetProperty("id").GetGuid() });
        Assert.AreEqual(0, Items(after, "attachments").Length);
        await AssertNotOfferedAsync(manager, "lanyard_companies_list", "lanyard_opening_hours_set", "lanyard_today_locations");
    }

    // Every tool that can be called with nothing filled in works for an Admin. It catches a tool
    // that lists fine but fails on its first real use.
    [TestMethod]
    public async Task EveryLookUpWithNoArguments_Answers()
    {
        foreach (CompanyFeature feature in Enum.GetValues<CompanyFeature>())
        {
            await SetFeatureAsync(feature, Ipswich, true);
        }

        (_, McpClient admin) = await SignInAsync("agentplatform", "Admin", "PlatformAdmin");
        await using McpClient _1 = admin;
        string[] prefixes = ["lanyard_my_", "lanyard_rota_", "lanyard_shift_", "lanyard_open_shifts", "lanyard_time_off", "lanyard_timesheets", "lanyard_clock_in", "lanyard_positions",
            "lanyard_staff_", "lanyard_contracts", "lanyard_people", "lanyard_roles", "lanyard_onboarding", "lanyard_companies", "lanyard_locations", "lanyard_opening",
            "lanyard_features", "lanyard_demo", "lanyard_two_factor", "lanyard_today", "lanyard_availability"];
        List<string> failed = [];
        int called = 0;

        foreach (McpClientTool tool in (await admin.ListToolsAsync()).Where(x => prefixes.Any(p => x.Name.StartsWith(p, StringComparison.Ordinal))))
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(tool.Description), tool.Name);

            if (tool.ProtocolTool.Annotations?.ReadOnlyHint == true && !(tool.JsonSchema.TryGetProperty("required", out JsonElement required) && required.GetArrayLength() > 0))
            {
                called++;
                ModelContextProtocol.Protocol.CallToolResult result = await CallRawAsync(admin, tool.Name);

                if (result.IsError == true)
                {
                    failed.Add($"{tool.Name}: {Text(result)}");
                }
            }
        }

        Assert.IsTrue(called > 25, $"Only {called} tools were called.");
        Assert.AreEqual(0, failed.Count, string.Join(Environment.NewLine, failed));
    }
}
