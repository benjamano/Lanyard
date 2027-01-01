using System.Text.Json;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentPartyPageToolsTests : AgentWorkTestBase
{
    private const string Secret = "Zanzibar nut";

    private static string Day => RotaTime.Today(DateTime.UtcNow).ToString("yyyy-MM-dd");

    private static async Task<Guid> AddAsync(McpClient client) => Id(await CallAsync(client, "lanyard_parties_add", new
    {
        date = Day, startTime = "10:00", endTime = "23:30", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890", children = 12, allergyNotes = Secret
    }));

    [TestMethod]
    public async Task NoTool_SaysWhatAnAllergyIs_OnlyThatOneWasGiven()
    {
        await TurnOnAsync(CompanyFeature.Parties);
        await TurnOnAsync(CompanyFeature.PartyPages);
        (_, McpClient manager) = await SignInAsync("allergymanager", "Manager");
        await using McpClient _m = manager;
        Guid party = await AddAsync(manager);
        await CallAsync(manager, "lanyard_party_page_link", new { partyId = party });

        foreach ((string tool, object arguments) in new (string, object)[]
        {
            ("lanyard_parties_get", new { partyId = party }),
            ("lanyard_parties_list", new { from = Day, to = Day }),
            ("lanyard_party_day_get", new { }),
            ("lanyard_whats_on", new { from = Day }),
            ("lanyard_today_get", new { }),
            ("lanyard_party_page_get", new { partyId = party }),
            ("lanyard_parties_update", new { partyId = party, addAllergy = "Egg" })
        })
        {
            string answer = (await CallAsync(manager, tool, arguments)).GetRawText();
            Assert.DoesNotContain(Secret, answer, tool);
            Assert.Contains("allergiesGiven", answer, tool);
        }

        await CallAsync(manager, "lanyard_parties_update", new { partyId = party, addAllergy = "egg" });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual($"{Secret}; Egg", (await ctx.PartyBookings.SingleAsync(x => x.Id == party)).AllergyNotes));
        string? lastChanged = (await CallAsync(manager, "lanyard_parties_get", new { partyId = party })).GetProperty("lastChanged").GetString();
        await CallAsync(manager, "lanyard_parties_update", new { partyId = party, allergyNotes = "", lastChanged });
        await WithDbAsync(async (ctx, _) => Assert.IsNull((await ctx.PartyBookings.SingleAsync(x => x.Id == party)).AllergyNotes));
    }

    [TestMethod]
    public async Task Manager_MakesAndTurnsOffALink_AndSetsWhatThePageSays()
    {
        await TurnOnAsync(CompanyFeature.Parties);
        await TurnOnAsync(CompanyFeature.PartyPages);
        (_, McpClient manager) = await SignInAsync("pagemanager", "Manager");
        await using McpClient _m = manager;
        Guid party = await AddAsync(manager);

        Assert.IsFalse((await CallAsync(manager, "lanyard_party_page_get", new { partyId = party })).GetProperty("hasLink").GetBoolean());
        StringAssert.Matches((await CallAsync(manager, "lanyard_party_page_link", new { partyId = party })).GetProperty("parentPage").GetString(), new("^https?://[^/]+/p/"));
        await CallAsync(manager, "lanyard_party_page_turn_off", new { partyId = party });
        Assert.IsFalse((await CallAsync(manager, "lanyard_party_page_get", new { partyId = party })).GetProperty("hasLink").GetBoolean());

        await CallAsync(manager, "lanyard_party_page_settings_update", new { phone = "01632 960114", whatToBring = "Socks" });
        JsonElement setup = await CallAsync(manager, "lanyard_party_page_settings_update", new { changesCloseDaysBefore = 3, whatToBring = "" });
        Assert.AreEqual("01632 960114", setup.GetProperty("phone").GetString());
        Assert.AreEqual(3, setup.GetProperty("changesCloseDaysBefore").GetInt32());
        Assert.IsTrue(!setup.TryGetProperty("whatToBring", out JsonElement bring) || bring.ValueKind == JsonValueKind.Null);
        await RefusalAsync(manager, "lanyard_party_page_settings_update", new { changesCloseDaysBefore = 99 });
    }

    [TestMethod]
    public async Task StaffAndOtherCompanies_AreRefused()
    {
        await TurnOnAsync(CompanyFeature.Parties);
        await TurnOnAsync(CompanyFeature.PartyPages);
        (int company, int location) = await AddOtherCompanyAsync();
        PartyBooking theirs = new()
        {
            Id = Guid.NewGuid(), CompanyId = company, LocationId = location, StartUtc = DateTime.UtcNow.AddDays(9), EndUtc = DateTime.UtcNow.AddDays(9).AddHours(2),
            ChildName = "Leo", ContactName = "Sam", ContactPhone = "1", ExpectedChildren = 4
        };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.PartyBookings.Add(theirs);
            await ctx.SaveChangesAsync();
        });
        await SetFeatureAsync(CompanyFeature.PartyPages, location, true);
        (_, McpClient admin) = await SignInAsync("pageadmin", "Admin");
        await using McpClient _a = admin;

        await RefusalAsync(admin, "lanyard_party_page_get", new { partyId = theirs.Id });
        await RefusalAsync(admin, "lanyard_party_page_link", new { partyId = theirs.Id });
        await RefusalAsync(admin, "lanyard_party_page_turn_off", new { partyId = theirs.Id });
        await RefusalAsync(admin, "lanyard_party_page_settings", new { locationId = location });

        (_, McpClient staff) = await SignInAsync("pagestaff", "Staff");
        await using McpClient _s = staff;
        await AssertNoToolsAsync(staff, "lanyard_party_page_get", "lanyard_party_page_link", "lanyard_party_page_turn_off", "lanyard_party_page_settings", "lanyard_party_page_settings_update");
    }
}
