using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.Parties;

// Automatic rooms through the real booking service and the real import, which share one assigner.
[TestClass]
public class PartyRoomAssignerTests
{
    private const string One = "Party Room 1";
    private const string Two = "Party Room 2";
    private const string ActingUser = "acting-user";
    private static readonly DateOnly Day = RotaTime.Today(DateTime.UtcNow).AddDays(30);

    private sealed class PassThroughProtector : IDataProtector, IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }

    private static PartyRoomAssigner Assigner() => new(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance);

    private static PartyBookingService Bookings(DbContextOptions<ApplicationDbContext> options) =>
        new(SchedulingTestHelpers.GetFactory(options), roomAssigner: Assigner());

    private static async Task<(DbContextOptions<ApplicationDbContext> Options, Location Location)> SeedAsync(bool on = true)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await SwitchOnAsync(options, location, on);

        return (options, location);
    }

    private static async Task SwitchOnAsync(DbContextOptions<ApplicationDbContext> options, Location location, bool on = true)
    {
        await using ApplicationDbContext ctx = new(options);
        PartyRoom two = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = Two, SortOrder = 1 };
        PartyRoom one = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = One };
        ctx.PartyRooms.AddRange(one, two);
        ctx.PartyLocationSettings.Add(new PartyLocationSettings
        {
            Id = Guid.NewGuid(),
            LocationId = location.Id,
            AutoRoomEnabled = on
        });
        ctx.PartyRoomRules.AddRange(
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, SortOrder = 0, Words = "shoot", WholeVenue = true },
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, SortOrder = 1, Words = "laser, lazer", RoomIds = [two.Id, one.Id] },
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, SortOrder = 2, Words = "play", RoomIds = [two.Id], IsActive = false },
            new PartyRoomRule { CompanyId = location.CompanyId, LocationId = location.Id, SortOrder = 3, AllOthers = true, RoomIds = [one.Id] });
        await ctx.SaveChangesAsync();
    }

    private static PartyBooking NewParty(Location location, string type, int hour, Action<PartyBooking>? configure = null)
    {
        PartyBooking booking = new()
        {
            CompanyId = location.CompanyId,
            LocationId = location.Id,
            StartUtc = RotaTime.ToUtc(Day, new TimeOnly(hour, 0)),
            EndUtc = RotaTime.ToUtc(Day, new TimeOnly(hour + 2, 0)),
            PartyType = type,
            ChildName = "Lily",
            ContactName = "Sam Parent",
            ContactPhone = "07700 900123",
            ExpectedChildren = 15
        };
        configure?.Invoke(booking);

        return booking;
    }

    private static async Task<PartyBooking> SaveAsync(DbContextOptions<ApplicationDbContext> options, PartyBooking booking)
    {
        Result<PartyBooking> result = await Bookings(options).SaveBookingAsync(SchedulingTestHelpers.AdminScope, booking, ActingUser);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    private static async Task<PartyBooking> ReadAsync(DbContextOptions<ApplicationDbContext> options, Guid id)
    {
        await using ApplicationDbContext ctx = new(options);

        return await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private static async Task ExpectAsync(DbContextOptions<ApplicationDbContext> options, Guid id, string? room, PartyRoomSource source)
    {
        PartyBooking booking = await ReadAsync(options, id);
        Assert.AreEqual(room, booking.Room);
        Assert.AreEqual(source, booking.RoomSource);
    }

    [TestMethod]
    public async Task SwitchedOff_NothingIsPlaced()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync(on: false);

        PartyBooking saved = await SaveAsync(options, NewParty(location, "Laser + Play", 10));

        await ExpectAsync(options, saved.Id, null, PartyRoomSource.NotChosen);
    }

    [TestMethod]
    public async Task NewBookings_GoWhereTheRuleSays_UnlessSomeoneChoseARoom()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();

        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));
        PartyBooking play = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking chosen = await SaveAsync(options, NewParty(location, "Play", 14, x => x.Room = Two));

        await ExpectAsync(options, laser.Id, Two, PartyRoomSource.Automatic);
        await ExpectAsync(options, play.Id, One, PartyRoomSource.Automatic);
        await ExpectAsync(options, chosen.Id, Two, PartyRoomSource.Person);
    }

    [TestMethod]
    public async Task SetRoom_StaysAsChosen_AndAnAutomaticPartyMakesWay()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));
        PartyBooking play = await SaveAsync(options, NewParty(location, "Play", 10));

        await Bookings(options).SetRoomAsync(SchedulingTestHelpers.AdminScope, play.Id, Two, ActingUser);

        await ExpectAsync(options, play.Id, Two, PartyRoomSource.Person);
        await ExpectAsync(options, laser.Id, One, PartyRoomSource.Automatic);

        await Bookings(options).SetRoomAsync(SchedulingTestHelpers.AdminScope, play.Id, null, ActingUser);
        await SaveAsync(options, NewParty(location, "Play", 14));

        await ExpectAsync(options, play.Id, null, PartyRoomSource.Person);
        await ExpectAsync(options, laser.Id, Two, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task Cancelling_FreesTheRoom_AndReinstatingGivesWay()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking first = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking second = await SaveAsync(options, NewParty(location, "Play", 11));
        await ExpectAsync(options, second.Id, null, PartyRoomSource.NotChosen);

        await Bookings(options).SetCancelledAsync(SchedulingTestHelpers.AdminScope, first.Id, true, ActingUser);
        await ExpectAsync(options, second.Id, One, PartyRoomSource.Automatic);

        await Bookings(options).SetCancelledAsync(SchedulingTestHelpers.AdminScope, first.Id, false, ActingUser);
        await ExpectAsync(options, second.Id, One, PartyRoomSource.Automatic);
        await ExpectAsync(options, first.Id, null, PartyRoomSource.Automatic);
    }

    // Switched on for new bookings only, after both were placed. Losing a room mustn't make one look old.
    [TestMethod]
    public async Task APartyThatLosesItsRoom_GetsTheNextFreeOne()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking first = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking second = await SaveAsync(options, NewParty(location, "Play", 14));

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.PartyLocationSettings.SingleAsync()).AutoRoomSinceUtc = DateTime.UtcNow.AddDays(1);
            await ctx.SaveChangesAsync();
        }

        PartyBooking moved = await ReadAsync(options, second.Id);
        (moved.StartUtc, moved.EndUtc) = (first.StartUtc, first.EndUtc);
        await SaveAsync(options, moved);
        await ExpectAsync(options, second.Id, null, PartyRoomSource.Automatic);

        await Bookings(options).SetCancelledAsync(SchedulingTestHelpers.AdminScope, first.Id, true, ActingUser);
        await ExpectAsync(options, second.Id, One, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task MovingAPartyToAnotherDay_FreesItsRoomForTheOneWaiting()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking first = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking waiting = await SaveAsync(options, NewParty(location, "Play", 10));

        PartyBooking moved = await ReadAsync(options, first.Id);
        moved.StartUtc = moved.StartUtc.AddDays(7);
        moved.EndUtc = moved.EndUtc.AddDays(7);
        await SaveAsync(options, moved);

        await ExpectAsync(options, first.Id, One, PartyRoomSource.Automatic);
        await ExpectAsync(options, waiting.Id, One, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task AFormOpenedBeforeTheRoomWasSet_DoesNotTakeItOff()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking first = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking second = await SaveAsync(options, NewParty(location, "Play", 10));
        PartyBooking form = await ReadAsync(options, second.Id);
        await Bookings(options).SetCancelledAsync(SchedulingTestHelpers.AdminScope, first.Id, true, ActingUser);

        form.Notes = "Bringing a cake";
        await SaveAsync(options, form);

        await ExpectAsync(options, second.Id, One, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task MovingToAnotherLocation_UsesTheRoomsThere()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        Location plain;

        await using (ApplicationDbContext ctx = new(options))
        {
            plain = new Location { CompanyId = location.CompanyId, Name = "Wisbech", IsActive = true };
            ctx.Locations.Add(plain);
            await ctx.SaveChangesAsync();
        }

        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));
        PartyBooking moved = await ReadAsync(options, laser.Id);
        moved.LocationId = plain.Id;
        await SaveAsync(options, moved);
        await ExpectAsync(options, laser.Id, null, PartyRoomSource.Automatic);

        // The form blanks the room when the location changes, which isn't someone choosing no room.
        PartyBooking back = await ReadAsync(options, laser.Id);
        (back.LocationId, back.Room, back.RoomSource) = (location.Id, null, PartyRoomSource.Person);
        await SaveAsync(options, back);
        await ExpectAsync(options, laser.Id, Two, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task ARemovedRoom_IsSkipped()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.PartyRooms.SingleAsync(x => x.Name == Two)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));

        await ExpectAsync(options, laser.Id, One, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task AWholeVenueParty_IsMarked_AndCannotBeGivenARoom()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking hire = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10));
        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));

        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);
        Assert.IsTrue((await ReadAsync(options, hire.Id)).TakesWholeVenue);
        await ExpectAsync(options, laser.Id, null, PartyRoomSource.NotChosen);

        Result<PartyBooking> refused = await Bookings(options).SetRoomAsync(SchedulingTestHelpers.AdminScope, hire.Id, One, ActingUser);
        Assert.AreEqual("This party has the whole venue, so it can't be given a room.", refused.Error);

        // A whole form saved with a room on it, as an agent or a page left open would.
        PartyBooking typed = await ReadAsync(options, hire.Id);
        (typed.Room, typed.RoomSource) = (One, PartyRoomSource.Person);
        await SaveAsync(options, typed);

        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);
        await ExpectAsync(options, laser.Id, null, PartyRoomSource.NotChosen);
    }

    [TestMethod]
    public async Task AWholeVenueParty_BookedWithARoom_StillGetsTheWholeVenue()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking byRule = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10, x => x.Room = One));
        PartyBooking hire = await SaveAsync(options, NewParty(location, "", 14, x => (x.Room, x.HireKind) = (One, PrivateHireKind.LaserTagAndPlay)));

        await ExpectAsync(options, byRule.Id, null, PartyRoomSource.WholeVenue);
        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);
    }

    [TestMethod]
    public async Task ForNewBookingsOnly_AWholeVenuePartyFromBefore_StillCannotBeGivenARoom()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking hire = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10));

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.PartyLocationSettings.SingleAsync()).AutoRoomSinceUtc = DateTime.UtcNow.AddHours(1);
            await ctx.SaveChangesAsync();
        }

        PartyBooking typed = await ReadAsync(options, hire.Id);
        (typed.Room, typed.RoomSource) = (One, PartyRoomSource.Person);
        await SaveAsync(options, typed);

        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);
    }

    [TestMethod]
    public async Task AWholeVenueParty_ThatHasStarted_KeepsIt_WhateverIsSavedOnIt()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking hire = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10));

        await using (ApplicationDbContext ctx = new(options))
        {
            PartyBooking started = await ctx.PartyBookings.SingleAsync();
            (started.StartUtc, started.EndUtc) = (DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddMinutes(110));
            await ctx.SaveChangesAsync();
        }

        Assert.IsTrue((await Bookings(options).SetRoomAsync(SchedulingTestHelpers.AdminScope, hire.Id, null, ActingUser)).IsSuccess);
        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);

        PartyBooking typed = await ReadAsync(options, hire.Id);
        (typed.Room, typed.RoomSource) = (One, PartyRoomSource.Person);
        await SaveAsync(options, typed);
        await ExpectAsync(options, hire.Id, null, PartyRoomSource.WholeVenue);
    }

    [TestMethod]
    public async Task SwitchedOff_AHireTakesTheRoomAPersonChooses()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync(on: false);
        PartyBooking hire = await SaveAsync(options, NewParty(location, "", 10, x => x.HireKind = PrivateHireKind.LaserTagAndPlay));
        Assert.IsTrue((await ReadAsync(options, hire.Id)).TakesWholeVenue);

        await Bookings(options).SetRoomAsync(SchedulingTestHelpers.AdminScope, hire.Id, One, ActingUser);

        await ExpectAsync(options, hire.Id, One, PartyRoomSource.Person);
    }

    [TestMethod]
    [DataRow(true, One, PartyRoomSource.Automatic)]
    [DataRow(false, null, PartyRoomSource.Automatic)]
    public async Task AWholeVenueParty_ThatBecomesAnotherType_GivesItBack(bool stillOn, string? room, PartyRoomSource source)
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking hire = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10));

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.PartyLocationSettings.SingleAsync()).AutoRoomEnabled = stillOn;
            await ctx.SaveChangesAsync();
        }

        PartyBooking changed = await ReadAsync(options, hire.Id);
        changed.PartyType = "Play";
        await SaveAsync(options, changed);

        await ExpectAsync(options, hire.Id, room, source);
    }

    [TestMethod]
    public async Task AWholeVenueParty_ThatNoRuleMatchesAnyMore_GivesItBack()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        PartyBooking hire = await SaveAsync(options, NewParty(location, "Shoot & Slide", 10));

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.PartyRoomRules.SingleAsync(x => x.AllOthers)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        PartyBooking changed = await ReadAsync(options, hire.Id);
        changed.PartyType = "Play";
        await SaveAsync(options, changed);
        Assert.IsFalse((await ReadAsync(options, hire.Id)).TakesWholeVenue);

        PartyBooking laser = await SaveAsync(options, NewParty(location, "Laser + Play", 10));
        await ExpectAsync(options, laser.Id, Two, PartyRoomSource.Automatic);
    }

    [TestMethod]
    public async Task Import_PlacesPartiesTogether_FollowsMoves_AndLeavesAnUnchangedRunAlone()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await SwitchOnAsync(options, location);
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(options);
        Mock<IJustStepClient> client = new();
        client.Setup(c => c.FetchBookedDatesAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyDictionary<string, DateTime>>.Ok(new Dictionary<string, DateTime>()));
        BookingImportService import = new(factory, factory, client.Object, new Mock<IOperationsAlertWriter>().Object, new PassThroughProtector(),
            TimeProvider.System, NullLogger<BookingImportService>.Instance, roomAssigner: Assigner());
        Result<BookingImportSettingsView> saved = await import.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(location.Id, true, "venue@example.com", "secret-password", 1, 7, 23), ActingUser);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        ExternalBookingDto Row(string reference, int hour, string type) => new(reference, Day, new TimeOnly(hour, 0), new TimeOnly(hour + 2, 0),
            type, "Contact", "07000000000", "Child", Day.AddYears(-7), 10, 180m, 50m, 130m, false);

        async Task<BookingImportRunView> RunAsync(params ExternalBookingDto[] rows)
        {
            client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Result<IReadOnlyList<ExternalBookingDto>>.Ok(rows));

            return await import.RunImportAsync(company.Id, location.Id, BookingImportTrigger.Scheduled);
        }

        async Task<string?> RoomAsync(string reference)
        {
            await using ApplicationDbContext ctx = new(options);

            return (await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.ExternalRef == reference)).Room;
        }

        await RunAsync(Row("play", 10, "Play Party."), Row("laser", 10, "Lazer, Play and Inflatable Party"), Row("second", 11, "Laser party"));

        Assert.AreEqual(Two, await RoomAsync("laser"));
        Assert.AreEqual(One, await RoomAsync("second"), "the laser room is taken, so the next free one");
        Assert.IsNull(await RoomAsync("play"));

        BookingImportRunView moved = await RunAsync(Row("play", 10, "Play Party."), Row("laser", 10, "Lazer, Play and Inflatable Party"), Row("second", 15, "Laser party"));

        Assert.AreEqual(1, moved.Updated, "rooms don't count as changes from Just Step");
        Assert.AreEqual(Two, await RoomAsync("second"));
        Assert.AreEqual(One, await RoomAsync("play"));

        BookingImportRunView same = await RunAsync(Row("play", 10, "Play Party."), Row("laser", 10, "Lazer, Play and Inflatable Party"), Row("second", 15, "Laser party"));

        Assert.AreEqual(BookingImportRunStatus.NoChanges, same.Status);

        async Task<string[]> PartiesAsync()
        {
            await using ApplicationDbContext ctx = new(options);

            return [.. (await ctx.PartyBookings.AsNoTracking().OrderBy(x => x.ExternalRef).ToListAsync())
                .Select(x => $"{x.ExternalRef} {x.Status} {x.Room} {x.RoomSource} {x.StartUtc:O} {x.UpdateDate:O}")];
        }

        string[] before = await PartiesAsync();

        foreach (string unreadable in new[] { JustStepClient.ReportChangedMessage, JustStepClient.PageTooLongMessage })
        {
            client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Result<IReadOnlyList<ExternalBookingDto>>.Fail(unreadable));

            BookingImportRunView failed = await import.RunImportAsync(company.Id, location.Id, BookingImportTrigger.Scheduled);

            Assert.AreEqual(BookingImportRunStatus.Failed, failed.Status);
            CollectionAssert.AreEqual(before, await PartiesAsync(), "a report that can't be read changes no booking and no room");
        }
    }

    private static async Task SetSizesAsync(DbContextOptions<ApplicationDbContext> options)
    {
        await using ApplicationDbContext ctx = new(options);
        (await ctx.PartyRooms.SingleAsync(x => x.Name == One)).MaxChildren = 20;
        (await ctx.PartyRooms.SingleAsync(x => x.Name == Two)).MaxChildren = 45;
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task ChangingTheNumberOfChildren_PlacesTheDayAgain_AndSavingItAgainMovesNobody()
    {
        (DbContextOptions<ApplicationDbContext> options, Location location) = await SeedAsync();
        await SetSizesAsync(options);
        PartyBooking first = await SaveAsync(options, NewParty(location, "Laser", 10, x => x.ExpectedChildren = 15));
        PartyBooking second = await SaveAsync(options, NewParty(location, "Laser", 11, x => x.ExpectedChildren = 12));
        await ExpectAsync(options, first.Id, Two, PartyRoomSource.Automatic);
        await ExpectAsync(options, second.Id, One, PartyRoomSource.Automatic);

        for (int i = 0; i < 2; i++)
        {
            PartyBooking bigger = await ReadAsync(options, second.Id);
            bigger.ExpectedChildren = 25;
            await SaveAsync(options, bigger);

            await ExpectAsync(options, first.Id, One, PartyRoomSource.Automatic);
            await ExpectAsync(options, second.Id, Two, PartyRoomSource.Automatic);
        }
    }

    [TestMethod]
    public async Task Import_WhenOnlyTheNumberOfChildrenChanges_PlacesTheDayAgain()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        await SwitchOnAsync(options, location);
        await SetSizesAsync(options);
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(options);
        Mock<IJustStepClient> client = new();
        client.Setup(c => c.FetchBookedDatesAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyDictionary<string, DateTime>>.Ok(new Dictionary<string, DateTime>()));
        BookingImportService import = new(factory, factory, client.Object, new Mock<IOperationsAlertWriter>().Object, new PassThroughProtector(),
            TimeProvider.System, NullLogger<BookingImportService>.Instance, roomAssigner: Assigner());
        Result<BookingImportSettingsView> saved = await import.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(location.Id, true, "venue@example.com", "secret-password", 1, 7, 23), ActingUser);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        async Task<string> RunAsync(int children)
        {
            ExternalBookingDto Row(string reference, int hour, int quantity) => new(reference, Day, new TimeOnly(hour, 0), new TimeOnly(hour + 2, 0),
                "Laser party", "Contact", "07000000000", "Child", Day.AddYears(-7), quantity, 180m, 50m, 130m, false);
            client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Result<IReadOnlyList<ExternalBookingDto>>.Ok([Row("a", 10, 15), Row("b", 11, children)]));
            await import.RunImportAsync(company.Id, location.Id, BookingImportTrigger.Scheduled);
            await using ApplicationDbContext ctx = new(options);

            return string.Join(", ", (await ctx.PartyBookings.AsNoTracking().OrderBy(x => x.ExternalRef).ToListAsync()).Select(x => $"{x.ExternalRef} {x.Room}"));
        }

        Assert.AreEqual("a Party Room 2, b Party Room 1", await RunAsync(12));
        Assert.AreEqual("a Party Room 1, b Party Room 2", await RunAsync(18));
    }
}
