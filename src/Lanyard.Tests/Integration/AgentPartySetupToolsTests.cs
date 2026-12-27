using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentPartySetupToolsTests : AgentWorkTestBase
{
    [TestMethod]
    public async Task Manager_SetsUpRoomsMenuAndTimes_AndPrintsAParty()
    {
        (_, McpClient manager) = await SignInAsync("setupmanager", "Manager");
        await using McpClient _m = manager;

        Guid room = Id(await CallAsync(manager, "lanyard_party_rooms_save", new { name = "Jungle" }));
        await CallAsync(manager, "lanyard_party_rooms_save", new { name = "Space" });
        await CallAsync(manager, "lanyard_party_rooms_move", new { roomId = room, up = false });
        Guid pizza = Id(await CallAsync(manager, "lanyard_party_menu_save", new { kind = "HotMain", name = "Pizza", allergens = "Contains: Gluten" }));
        await CallAsync(manager, "lanyard_party_menu_save", new { itemId = pizza, name = "Cheese pizza" });
        await CallAsync(manager, "lanyard_party_settings_set_times", new { lengthMinutes = 90, eatAfterMinutes = 45 });
        JsonElement setup = await CallAsync(manager, "lanyard_party_settings_set_times", new { laserTagAfterMinutes = -1 });

        Assert.AreEqual(90, setup.GetProperty("lengthMinutes").GetInt32());
        Assert.AreEqual(45, setup.GetProperty("eatAfterMinutes").GetInt32());
        CollectionAssert.AreEqual(new[] { "Space", "Jungle" }, Items(setup, "rooms").Select(x => x.GetProperty("name").GetString()).ToArray());
        JsonElement item = Items(setup, "menu").Single(x => Id(x) == pizza);
        Assert.AreEqual("Cheese pizza", item.GetProperty("name").GetString());
        Assert.AreEqual("Contains: Gluten", item.GetProperty("allergens").GetString());

        Guid party = Id(await CallAsync(manager, "lanyard_parties_add", new { date = "2027-07-10", startTime = "14:00", endTime = "16:00", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890", children = 12 }));
        await CallAsync(manager, "lanyard_parties_set_room", new { partyId = party, room = "Jungle" });
        await CallAsync(manager, "lanyard_party_rooms_save", new { roomId = room, name = "Rainforest" });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual("Rainforest", (await ctx.PartyBookings.SingleAsync(x => x.Id == party)).Room));
        Assert.IsFalse((await CallAsync(manager, "lanyard_parties_staffing_check", new { partyId = party })).GetProperty("rotaNeedsChanging").GetBoolean());

        CallToolResult printed = await CallRawAsync(manager, "lanyard_parties_print", new { partyId = party, printout = "FoodSheet" });
        Assert.AreNotEqual(true, printed.IsError, Text(printed));
        StringAssert.Contains(JsonSerializer.Serialize(printed.Content), "application/pdf");

        // Only an Admin decides where children's names are used.
        await RefusalAsync(manager, "lanyard_party_settings_set_names", new { showOnScreens = true });
    }

    [TestMethod]
    public async Task Manager_PreviewsAndSwitchesOnAutomaticRooms()
    {
        (_, McpClient manager) = await SignInAsync("autoroomsmanager", "Manager");
        await using McpClient _m = manager;

        await CallAsync(manager, "lanyard_party_rooms_save", new { name = "Jungle" });
        Guid laserRoom = Id(await CallAsync(manager, "lanyard_party_rooms_save", new { name = "Space" }));
        await CallAsync(manager, "lanyard_parties_add", new { date = "2027-07-10", startTime = "14:00", endTime = "16:00", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890", children = 12, partyType = "Laser" });
        await RefusalAsync(manager, "lanyard_party_auto_rooms_set", new { on = true });

        JsonElement preview = await CallAsync(manager, "lanyard_party_auto_rooms_preview", new { laserRoomId = laserRoom });
        Assert.AreEqual(1, Items(preview, "rooms").Single(x => x.GetProperty("room").GetString() == "Space").GetProperty("parties").GetInt32());

        JsonElement on = await CallAsync(manager, "lanyard_party_auto_rooms_set", new { on = true, laserRoomId = laserRoom, includePartiesAlreadyBooked = true });
        Assert.IsTrue(on.GetProperty("on").GetBoolean());

        JsonElement party = Items(await CallAsync(manager, "lanyard_parties_list", new { from = "2027-07-10" }), "parties").Single();
        Assert.AreEqual("Space", party.GetProperty("room").GetString());
        Assert.IsTrue(party.GetProperty("roomSetAutomatically").GetBoolean());

        JsonElement off = await CallAsync(manager, "lanyard_party_auto_rooms_set", new { on = false });
        Assert.IsFalse(off.GetProperty("on").GetBoolean());
        Assert.AreEqual("Space", off.GetProperty("laserRoom").GetString());
        await RefusalAsync(manager, "lanyard_party_auto_rooms_set", new { on = true, locationId = Wisbech });
    }

    [TestMethod]
    public async Task StaffingLine_IsForAPartyTypeOrAPrivateHire_NeverBoth()
    {
        StaffPosition host = new() { CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, Name = "Party host" };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.StaffPositions.Add(host);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient manager) = await SignInAsync("staffingmanager", "Manager");
        await using McpClient _m = manager;
        await RefusalAsync(manager, "lanyard_party_staffing_save", new { positionId = host.Id, staff = 1, partyType = "Laser", privateHireKind = "LaserTagOnly" });
        Guid line = Id(await CallAsync(manager, "lanyard_party_staffing_save", new { positionId = host.Id, staff = 1, privateHireKind = "LaserTagOnly" }));

        await CallAsync(manager, "lanyard_party_staffing_save", new { ruleId = line, partyType = "Laser", staff = 3 });
        await WithDbAsync(async (ctx, _) =>
        {
            PartyStaffingRule stored = await ctx.PartyStaffingRules.SingleAsync(x => x.Id == line);
            Assert.IsNull(stored.HireKind);
            Assert.AreEqual("Laser", stored.PartyType);
            Assert.AreEqual(3, stored.StaffCount);
        });
    }

    [TestMethod]
    public async Task Printout_TakesOnlyPicturesFromTheirOwnFiles()
    {
        (int company, _) = await AddOtherCompanyAsync();
        FileMetadata theirs = new() { FileName = "a.png", FilePath = "a.png", ContentType = "image/png", CompanyId = company, IsActive = true };
        FileMetadata text = new() { FileName = "a.txt", FilePath = "a.txt", ContentType = "text/plain", CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, IsActive = true };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.AddRange(theirs, text);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient manager) = await SignInAsync("printmanager", "Manager");
        await using McpClient _m = manager;
        await RefusalAsync(manager, "lanyard_party_printouts_update", new { printout = "Voucher", artworkFileId = theirs.Id.ToString() });
        await RefusalAsync(manager, "lanyard_party_printouts_update", new { printout = "Voucher", artworkFileId = text.Id.ToString() });

        JsonElement before = await CallAsync(manager, "lanyard_party_printouts_get", new { printout = "Voucher" });
        JsonElement after = await CallAsync(manager, "lanyard_party_printouts_update", new { printout = "Voucher", voucherValidMonths = 6 });
        Assert.AreEqual(6, after.GetProperty("voucherValidMonths").GetInt32());
        Assert.AreEqual(before.GetProperty("boxes").GetRawText(), after.GetProperty("boxes").GetRawText());
    }

    [TestMethod]
    public async Task OtherLocations_AndStaff_AreRefused()
    {
        await SetPartiesAsync(Wisbech, true);
        PartyRoom wisbech = new() { LocationId = Wisbech, Name = "Theirs" };
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.PartyRooms.Add(wisbech);
            await ctx.SaveChangesAsync();
        });

        (_, McpClient manager) = await SignInAsync("setupmanager", "Manager");
        await using McpClient _m = manager;
        await RefusalAsync(manager, "lanyard_party_settings_get", new { locationId = Wisbech });
        await RefusalAsync(manager, "lanyard_party_rooms_save", new { name = "Mine", locationId = Wisbech });
        await RefusalAsync(manager, "lanyard_party_rooms_remove", new { roomId = wisbech.Id });

        (_, McpClient staff) = await SignInAsync("setupstaff", "Staff");
        await using McpClient _s = staff;
        await RefusalAsync(staff, "lanyard_party_settings_get");
        await RefusalAsync(staff, "lanyard_party_rooms_save", new { name = "Mine" });
    }

    [TestMethod]
    public async Task BookingImport_IsForAdmins_AndNeverGivesTheLoginOut()
    {
        const string login = "import-login@example.com";
        const string secret = "not-a-real-password";
        (_, McpClient admin) = await SignInAsync("importadmin", "Admin");
        await using McpClient _a = admin;
        (_, int otherLocation) = await AddOtherCompanyAsync();

        string saved = (await CallAsync(admin, "lanyard_booking_import_update", new { newUsername = login, newPassword = secret, everyHours = 2 })).GetRawText();
        string changed = (await CallAsync(admin, "lanyard_booking_import_update", new { fromHour = 9 })).GetRawText();
        JsonElement read = await CallAsync(admin, "lanyard_booking_import_get");

        Assert.IsTrue(read.GetProperty("loginSaved").GetBoolean(), "Changing the hours keeps the login.");
        Assert.AreEqual(2, read.GetProperty("everyHours").GetInt32());

        foreach (string answer in new[] { saved, changed, read.GetRawText() })
        {
            Assert.IsFalse(answer.Contains(login) || answer.Contains(secret), answer);
        }

        await RefusalAsync(admin, "lanyard_booking_import_get", new { locationId = otherLocation });
        (_, McpClient manager) = await SignInAsync("importmanager", "Manager");
        await using McpClient _m = manager;
        await AssertNoToolsAsync(manager, "lanyard_booking_import_get", "lanyard_booking_import_update", "lanyard_booking_import_run");
        await RefusalAsync(manager, "lanyard_booking_import_get");
    }
}
