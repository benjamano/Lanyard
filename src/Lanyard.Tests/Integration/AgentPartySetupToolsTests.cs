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
    public async Task Admin_PreviewsAndSavesRoomRules()
    {
        (_, McpClient admin) = await SignInAsync("roomrulesadmin", "Admin");
        (_, McpClient manager) = await SignInAsync("roomrulesmanager", "Manager");
        await using McpClient _a = admin;
        await using McpClient _m = manager;

        Guid jungle = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Jungle" }));
        Guid space = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Space" }));

        async Task BookAsync(string name, string start, string end, string type) => await CallAsync(admin, "lanyard_parties_add",
            new { date = "2027-07-10", startTime = start, endTime = end, childName = name, contactName = "Sam", contactPhone = "01234 567890", children = 12, partyType = type });

        await BookAsync("Ava", "14:00", "16:00", "Laser");
        await BookAsync("Max", "10:00", "12:00", "Shoot & Slide");

        object[] rules =
        [
            new { words = "shoot", wholeVenue = true, roomIds = Array.Empty<Guid>() },
            new { words = "laser", wholeVenue = false, roomIds = new[] { space, jungle }, fromMinutes = 25 },
            new { wholeVenue = false, roomIds = new[] { jungle } }
        ];

        JsonElement preview = await CallAsync(admin, "lanyard_party_room_rules_preview", new { rules });
        Assert.AreEqual(1, Items(preview, "rooms").Single(x => x.GetProperty("room").GetString() == "Space").GetProperty("after").GetInt32());

        JsonElement on = await CallAsync(admin, "lanyard_party_room_rules_set", new { on = true, rules, includePartiesAlreadyBooked = true });
        Assert.IsTrue(on.GetProperty("on").GetBoolean());
        Assert.AreEqual(25, Items(on, "rules").ElementAt(1).GetProperty("fromMinutes").GetInt32());

        List<JsonElement> parties = [.. Items(await CallAsync(admin, "lanyard_parties_list", new { from = "2027-07-10" }), "parties")];
        JsonElement ava = parties.Single(x => x.GetProperty("room").ValueKind == JsonValueKind.String);
        Assert.AreEqual("Space", ava.GetProperty("room").GetString());
        Assert.IsTrue(ava.GetProperty("roomSetAutomatically").GetBoolean());
        Assert.AreEqual(1, parties.Count(x => x.GetProperty("wholeVenue").GetBoolean()));

        JsonElement off = await CallAsync(admin, "lanyard_party_room_rules_set", new { on = false });
        Assert.IsFalse(off.GetProperty("on").GetBoolean());
        Assert.AreEqual(3, Items(off, "rules").Count());

        await RefusalAsync(admin, "lanyard_party_room_rules_set", new { on = true, rules = rules.Take(2) });
        await RefusalAsync(admin, "lanyard_party_room_rules_set", new { on = false, rules });
        Assert.IsFalse((await manager.ListToolsAsync()).Any(x => x.Name.StartsWith("lanyard_party_room_rules", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RoomSizes_AreSavedKeptAndCleared_AndSayWhichPartiesAreTooBig()
    {
        (_, McpClient admin) = await SignInAsync("roomsizesadmin", "Admin");
        await using McpClient _a = admin;

        Guid small = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Jungle", holdsUpTo = 20 }));
        Guid big = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Space" }));

        async Task<int?> HoldsAsync(object change)
        {
            JsonElement holds = (await CallAsync(admin, "lanyard_party_rooms_save", change)).GetProperty("holdsUpTo");

            return holds.ValueKind == JsonValueKind.Null ? null : holds.GetInt32();
        }

        Assert.AreEqual(45, await HoldsAsync(new { roomId = big, holdsUpTo = 45 }), "the name can be left out");
        Assert.AreEqual(45, await HoldsAsync(new { roomId = big, name = "Outer space" }), "a rename keeps the size");
        Assert.IsNull(await HoldsAsync(new { roomId = big, holdsUpTo = 0 }));
        Assert.AreEqual(45, await HoldsAsync(new { roomId = big, holdsUpTo = 45 }));
        await RefusalAsync(admin, "lanyard_party_rooms_save", new { roomId = big, holdsUpTo = -1 });
        await RefusalAsync(admin, "lanyard_party_rooms_save", new { holdsUpTo = 10 });

        await CallAsync(admin, "lanyard_party_room_rules_set", new { on = true, rules = new[] { new { wholeVenue = false, roomIds = new[] { small, big } } } });
        Guid party = Id(await CallAsync(admin, "lanyard_parties_add", new { date = "2027-07-10", startTime = "14:00", endTime = "16:00", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890", children = 52 }));

        JsonElement rules = await CallAsync(admin, "lanyard_party_room_rules_get");
        Assert.AreEqual(20, Items(rules, "rooms").Single(x => Id(x) == small).GetProperty("holdsUpTo").GetInt32());
        JsonElement waiting = Items(rules, "needRoom").Single();
        Assert.AreEqual(52, waiting.GetProperty("children").GetInt32());
        CollectionAssert.AreEqual(new[] { "Jungle", "Outer space" }, waiting.GetProperty("tooBigFor").EnumerateArray().Select(x => x.GetString()).ToArray());

        string put = (await CallAsync(admin, "lanyard_parties_set_room", new { partyId = party, room = "Jungle" })).GetProperty("message").GetString()!;
        StringAssert.Contains(put, "is in Jungle");
        StringAssert.Contains(put, "holds up to 20 children, and 52 are coming");
        Assert.IsFalse((await CallAsync(admin, "lanyard_parties_set_room", new { partyId = party })).GetProperty("message").GetString()!.Contains("holds"));
    }

    [TestMethod]
    public async Task ARoomSizeThatMovesBookedParties_IsOnlySavedOnceTheMovesAreAgreed()
    {
        (_, McpClient admin) = await SignInAsync("roommovesadmin", "Admin");
        await using McpClient _a = admin;
        Guid small = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Jungle" }));
        Guid big = Id(await CallAsync(admin, "lanyard_party_rooms_save", new { name = "Space" }));
        await CallAsync(admin, "lanyard_party_room_rules_set", new { on = true, includePartiesAlreadyBooked = true, rules = new[] { new { wholeVenue = false, roomIds = new[] { small, big } } } });
        Guid party = Id(await CallAsync(admin, "lanyard_parties_add", new { date = "2027-07-10", startTime = "14:00", endTime = "16:00", childName = "Ava", contactName = "Sam", contactPhone = "01234 567890", children = 30 }));

        async Task<string?> RoomAsync()
        {
            string? room = null;
            await WithDbAsync(async (ctx, _) => room = (await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.Id == party)).Room);

            return room;
        }

        JsonElement move = Items(await CallAsync(admin, "lanyard_party_rooms_preview", new { roomId = small, holdsUpTo = 20 }), "changes").Single();
        Assert.AreEqual("Jungle", move.GetProperty("from").GetString());
        Assert.AreEqual("Space", move.GetProperty("to").GetString());

        await RefusalAsync(admin, "lanyard_party_rooms_save", new { roomId = small, holdsUpTo = 20 });
        Assert.AreEqual("Jungle", await RoomAsync());

        await CallAsync(admin, "lanyard_party_rooms_save", new { roomId = small, holdsUpTo = 20, moveBookedParties = true });
        Assert.AreEqual("Space", await RoomAsync());
        await CallAsync(admin, "lanyard_party_rooms_save", new { roomId = small, holdsUpTo = 25 });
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
        await RefusalAsync(manager, "lanyard_party_rooms_save", new { roomId = wisbech.Id, holdsUpTo = 5 });
        await RefusalAsync(manager, "lanyard_party_rooms_preview", new { roomId = wisbech.Id, holdsUpTo = 5 });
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

        JsonElement bringIn = (await CallAsync(admin, "lanyard_booking_import_bring_in", new { privateHires = true, justStepType = "Exclusive hire", countsAs = "PlayOnly" })).GetProperty("bringIn");
        Assert.IsTrue(bringIn.GetProperty("privateHires").GetBoolean());
        Assert.IsFalse(bringIn.GetProperty("typedRequests").GetBoolean());
        Assert.AreEqual("PlayOnly", bringIn.GetProperty("partyTypes")[0].GetProperty("countsAs").GetString());
        await RefusalAsync(admin, "lanyard_booking_import_bring_in", new { countsAs = "PlayOnly" });
        await RefusalAsync(admin, "lanyard_booking_import_bring_in", new { food = true, locationId = otherLocation });

        await RefusalAsync(admin, "lanyard_booking_import_get", new { locationId = otherLocation });
        (_, McpClient manager) = await SignInAsync("importmanager", "Manager");
        await using McpClient _m = manager;
        await AssertNoToolsAsync(manager, "lanyard_booking_import_get", "lanyard_booking_import_update", "lanyard_booking_import_bring_in", "lanyard_booking_import_run");
        await RefusalAsync(manager, "lanyard_booking_import_get");
    }
}
