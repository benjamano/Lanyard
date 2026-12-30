using System.Text.Json;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentPartyDayToolsTests : AgentWorkTestBase
{
    private const string Get = "lanyard_party_day_get", Mark = "lanyard_party_day_mark", Undo = "lanyard_party_day_undo", Move = "lanyard_party_day_move";

    [TestInitialize]
    public Task Setup() => TurnOnAsync(CompanyFeature.Parties);

    private async Task<PartyBooking> AddPartyAsync(int companyId, int locationId)
    {
        DateTime noon = RotaTime.StartOfDayUtc(RotaTime.Today(DateTime.UtcNow)).AddHours(12);
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            LocationId = locationId,
            StartUtc = noon,
            EndUtc = noon.AddHours(2),
            ChildName = "Ava",
            ContactName = "Sam Parent",
            ContactPhone = "07700 900123",
            ExpectedChildren = 12,
            TotalPrice = 987m,
            CreateDate = noon.AddDays(-20),
            CreateByUserId = "manager"
        };

        await WithDbAsync(async (ctx, _) =>
        {
            ctx.PartyBookings.Add(party);
            await ctx.SaveChangesAsync();
        });

        return party;
    }

    private async Task<int> CompanyAsync()
    {
        int company = 0;
        await WithDbAsync(async (ctx, _) => company = (await ctx.Locations.SingleAsync(x => x.Id == Ipswich)).CompanyId);

        return company;
    }

    [TestMethod]
    public async Task Staff_MarkUndoAndMoveAParty_WithoutSeeingPrices()
    {
        PartyBooking party = await AddPartyAsync(await CompanyAsync(), Ipswich);
        (string staffId, McpClient staff) = await SignInAsync("partystaff", "Staff");
        await using McpClient _s = staff;

        JsonElement today = await CallAsync(staff, Get);
        Assert.AreEqual(party.Id, Id(Items(today, "parties").Single(), "partyId"));
        Assert.IsFalse(today.GetRawText().Contains("987"), "A price reached a member of staff.");

        await RefusalAsync(staff, Mark, new { partyId = party.Id, step = "Finish" });
        Assert.AreEqual("Finish", (await CallAsync(staff, Mark, new { partyId = party.Id, step = "Arrival" })).GetProperty("nextStep").GetString());
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(staffId, (await ctx.PartyDaySteps.SingleAsync()).DoneByUserId));

        Assert.AreEqual(15, (await CallAsync(staff, Move, new { partyId = party.Id, minutesLate = 15 })).GetProperty("movedLaterMinutes").GetInt32());
        Assert.AreEqual("Arrival", (await CallAsync(staff, Undo, new { partyId = party.Id, step = "Arrival" })).GetProperty("nextStep").GetString());
    }

    [TestMethod]
    public async Task AnotherCompanysParties_AreOutOfReach_EvenForAnAdmin()
    {
        (int company, int location) = await AddOtherCompanyAsync();
        PartyBooking theirs = await AddPartyAsync(company, location);
        (_, McpClient admin) = await SignInAsync("partyadmin", "Admin");
        await using McpClient _a = admin;

        await RefusalAsync(admin, Get, new { locationId = location });
        await RefusalAsync(admin, Mark, new { partyId = theirs.Id, step = "Arrival" });
        await RefusalAsync(admin, Undo, new { partyId = theirs.Id, step = "Arrival" });
        await RefusalAsync(admin, Move, new { partyId = theirs.Id, minutesLate = 15 });
    }

    [TestMethod]
    public async Task Staff_CantUseAnotherLocationInTheirCompany()
    {
        int company = await CompanyAsync();
        Location other = new() { Name = "Across town", CompanyId = company };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.Locations.Add(other);
            await ctx.SaveChangesAsync();
        });
        await SetFeatureAsync(CompanyFeature.Parties, other.Id, true);
        PartyBooking theirs = await AddPartyAsync(company, other.Id);
        (_, McpClient staff) = await SignInAsync("partystaff", "Staff");
        await using McpClient _s = staff;

        await RefusalAsync(staff, Get, new { locationId = other.Id });
        await RefusalAsync(staff, Mark, new { partyId = theirs.Id, step = "Arrival" });
        await RefusalAsync(staff, Move, new { partyId = theirs.Id, minutesLate = 15 });
    }
}
