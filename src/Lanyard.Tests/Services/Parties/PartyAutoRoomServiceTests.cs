using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyAutoRoomServiceTests
{
    private const string One = "Party Room 1";
    private const string Two = "Party Room 2";
    private const string ActingUser = "acting-user";
    private static readonly DateOnly Day = RotaTime.Today(DateTime.UtcNow).AddDays(30);

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Location _location = null!;
    private Guid _one;
    private Guid _two;

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, _location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);

        await using ApplicationDbContext ctx = new(_options);
        (_one, _two) = (Guid.NewGuid(), Guid.NewGuid());
        ctx.PartyRooms.AddRange(new PartyRoom { Id = _one, LocationId = _location.Id, Name = One }, new PartyRoom { Id = _two, LocationId = _location.Id, Name = Two, SortOrder = 1 });
        await ctx.SaveChangesAsync();
    }

    private static PartyRoomAssigner Assigner() => new(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance);

    private PartyAutoRoomService Service() => new(SchedulingTestHelpers.GetFactory(_options), Assigner(), TimeProvider.System, NullLogger<PartyAutoRoomService>.Instance);

    private LocationScope Admin => SchedulingTestHelpers.AdminScope with { CompanyId = _location.CompanyId };

    private static AutoRoomRule WholeVenue(string words) => new(Guid.Empty, words, false, false, WholeVenue: true, []);

    private AutoRoomRule Laser(string words = "laser") => new(Guid.Empty, words, false, false, false, [_two, _one]);

    private AutoRoomRule Others() => new(Guid.Empty, null, false, AllOthers: true, false, [_one]);

    private AutoRoomsInput Input(bool includeBooked = false, params AutoRoomRule[] rules) => new(true, 30, rules.Length == 0 ? [WholeVenue("shoot"), Laser(), Others()] : [.. rules], includeBooked);

    private async Task<AutoRooms> SaveAsync(AutoRoomsInput input)
    {
        Result<AutoRooms> result = await Service().SaveAsync(Admin, _location.Id, input, ActingUser);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    private async Task<AutoRooms> GetAsync() => (await Service().GetAsync(Admin, _location.Id)).Data!;

    private async Task<Guid> BookedAsync(string type, int hour, string? room = null, PartyRoomSource source = PartyRoomSource.NotChosen, PrivateHireKind? hire = null, int children = 0, DateTime? created = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = _location.CompanyId,
            LocationId = _location.Id,
            PartyType = type,
            HireKind = hire,
            ChildName = "Lily",
            ExpectedChildren = children,
            Room = room,
            RoomSource = source,
            StartUtc = RotaTime.ToUtc(Day, new TimeOnly(hour, 0)),
            EndUtc = RotaTime.ToUtc(Day, new TimeOnly(hour + 2, 0)),
            CreateDate = created ?? DateTime.UtcNow.AddDays(-1)
        };
        await using ApplicationDbContext ctx = new(_options);
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();

        return party.Id;
    }

    private async Task<string?> RoomAsync(Guid id)
    {
        await using ApplicationDbContext ctx = new(_options);

        return (await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.Id == id)).Room;
    }

    private async Task<Guid> BookNowAsync(string type, int hour)
    {
        PartyBookingService bookings = new(SchedulingTestHelpers.GetFactory(_options), roomAssigner: Assigner());
        Result<PartyBooking> saved = await bookings.SaveBookingAsync(SchedulingTestHelpers.AdminScope, new PartyBooking
        {
            CompanyId = _location.CompanyId,
            LocationId = _location.Id,
            StartUtc = RotaTime.ToUtc(Day, new TimeOnly(hour, 0)),
            EndUtc = RotaTime.ToUtc(Day, new TimeOnly(hour + 2, 0)),
            PartyType = type,
            ChildName = "Max",
            ContactName = "Sam Parent",
            ContactPhone = "07700 900123",
            ExpectedChildren = 10
        }, ActingUser);
        Assert.IsTrue(saved.IsSuccess, saved.Error);

        return saved.Data!.Id;
    }

    [TestMethod]
    public async Task Get_IsOffToStartWith_WithEveryRoomForAllParties()
    {
        AutoRooms rooms = await GetAsync();

        Assert.IsFalse(rooms.IsOn);
        Assert.AreEqual(30, rooms.ClearMinutes);
        AutoRoomRule only = rooms.Rules.Single();
        Assert.IsTrue(only.AllOthers);
        CollectionAssert.AreEqual(new[] { _one, _two }, only.RoomIds);
        Result<PartyRoomSetup?> setup = await Service().GetSetupAsync(_location.Id);
        Assert.IsTrue(setup.IsSuccess);
        Assert.IsNull(setup.Data);
    }

    [TestMethod]
    public async Task Get_CountsWhatTheComingPartiesAre()
    {
        await BookedAsync("Laser + Play", 10);
        await BookedAsync("Laser + Play ", 14);
        await BookedAsync("Play", 10);
        await BookedAsync("", 16, hire: PrivateHireKind.PlayOnly);
        await BookedAsync("", 18, hire: PrivateHireKind.LaserTagAndPlay);

        CollectionAssert.AreEqual(new[]
        {
            new UpcomingPartyType("Laser + Play", null, 2),
            new UpcomingPartyType("", PrivateHireKind.PlayOnly, 1),
            new UpcomingPartyType("Play", null, 1)
        }, (await GetAsync()).Types);
    }

    [TestMethod]
    public async Task Preview_SaysWhatWouldChange_AndMatchesWhatSavingDoes()
    {
        Guid laser = await BookedAsync("Laser + Play", 10);
        Guid second = await BookedAsync("Laser", 11);
        Guid play = await BookedAsync("Play", 10);
        Guid slide = await BookedAsync("Shoot & Slide", 18);
        Guid chosen = await BookedAsync("Play", 15, Two, PartyRoomSource.Person);

        AutoRoomsPreview preview = (await Service().PreviewAsync(Admin, _location.Id, Input())).Data!;

        CollectionAssert.AreEqual(new[]
        {
            new AutoRoomCount(One, 0, 1), new AutoRoomCount(Two, 1, 2), new AutoRoomCount("Whole venue", 0, 1), new AutoRoomCount("No room", 4, 1)
        }, preview.Rooms);
        CollectionAssert.AreEquivalent(new (Guid, string?)[] { (laser, Two), (second, One), (play, null), (slide, "Whole venue") },
            preview.Changes.Select(x => (x.Id, x.To)).ToArray());
        Assert.IsNull(await RoomAsync(laser), "only a preview");
        Assert.AreEqual(0, (await GetAsync()).Rules.Count(x => !x.AllOthers));

        AutoRooms on = await SaveAsync(Input(includeBooked: true));

        Assert.AreEqual(Two, await RoomAsync(laser));
        Assert.AreEqual(One, await RoomAsync(second));
        Assert.AreEqual(Two, await RoomAsync(chosen));
        Assert.IsTrue(on.CoversBooked);
        Assert.AreEqual(play, on.NeedRoom.Single().Id, "the whole-venue party doesn't need one");
        Assert.AreEqual(1, (await Service().PreviewAsync(Admin, _location.Id, Input())).Data!.Changes.Count, "only the one that still has none");
    }

    [TestMethod]
    public async Task NewBookingsOnly_NeverPlacesTheOlderOnesLater()
    {
        Guid older = await BookedAsync("Laser + Play", 10);
        Guid leftWithout = await BookedAsync("Play", 10, source: PartyRoomSource.Automatic);

        AutoRooms on = await SaveAsync(Input());
        Assert.IsFalse(on.CoversBooked);
        Assert.AreEqual(2, on.NeedRoom.Count, "they still have to be given one by hand");

        Guid added = await BookNowAsync("Laser + Play", 14);

        Assert.AreEqual(Two, await RoomAsync(added));
        Assert.IsNull(await RoomAsync(older));
        Assert.IsNull(await RoomAsync(leftWithout));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AHireWithARoomSomeoneChose_ChangesToTheWholeVenue_UnlessOnlyNewBookingsAreAskedFor(bool includeBooked)
    {
        Guid hire = await BookedAsync("Shoot & Slide", 10, One, PartyRoomSource.Person);

        AutoRoomChange change = (await Service().PreviewAsync(Admin, _location.Id, Input())).Data!.Changes.Single();
        Assert.AreEqual((hire, One, "Whole venue"), (change.Id, change.From, change.To));

        await SaveAsync(Input(includeBooked));
        await BookNowAsync("Laser + Play", 10);

        Assert.AreEqual(includeBooked ? null : One, await RoomAsync(hire));
    }

    [TestMethod]
    public async Task ChangingTheRules_KeepsReordersAndRemovesThem()
    {
        AutoRooms first = await SaveAsync(Input());
        AutoRoomRule laser = first.Rules[1];

        AutoRooms changed = await SaveAsync(Input(false, laser with { Words = " quasar ,, laser", FromMinutes = 25 }, new(Guid.Empty, null, AnyPrivateHire: true, false, true, []), first.Rules[2]));

        CollectionAssert.AreEqual(new string?[] { "quasar, laser", null, null }, changed.Rules.Select(x => x.Words).ToArray());
        Assert.AreEqual(laser.Id, changed.Rules[0].Id);
        Assert.AreEqual(25, changed.Rules[0].FromMinutes);
        Assert.IsTrue(changed.Rules[1].AnyPrivateHire);
        CollectionAssert.AreEqual(new[] { _two, _one }, changed.Rules[0].RoomIds);

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual("shoot", (await ctx.PartyRoomRules.SingleAsync(x => !x.IsActive)).Words);
    }

    [TestMethod]
    public async Task SavingForBookedPartiesToo_OnlyMovesTheOnesTheNewRulesMove()
    {
        Guid quasar = await BookedAsync("Quasar", 10);
        Guid play = await BookedAsync("Play", 14);
        await SaveAsync(Input(includeBooked: true));
        Assert.AreEqual(One, await RoomAsync(quasar));

        await SaveAsync(Input(includeBooked: true, WholeVenue("shoot"), Laser("laser, quasar"), Others() with { RoomIds = [_one, _two] }));

        Assert.AreEqual(Two, await RoomAsync(quasar));
        Assert.AreEqual(One, await RoomAsync(play));
    }

    [TestMethod]
    public async Task SwitchingOff_LeavesRoomsAndKeepsTheRules()
    {
        Guid party = await BookedAsync("Laser + Play", 10);
        await SaveAsync(Input(includeBooked: true));

        AutoRooms off = await SaveAsync(new AutoRoomsInput(false, 0, []));
        Guid added = await BookNowAsync("Laser + Play", 14);

        Assert.IsFalse(off.IsOn);
        Assert.AreEqual(3, off.Rules.Count);
        Assert.AreEqual(30, off.ClearMinutes);
        Assert.AreEqual(Two, await RoomAsync(party));
        Assert.IsNull(await RoomAsync(added));
    }

    [TestMethod]
    public async Task ARemovedRoom_IsStillNamed_AndGoesOnTheNextSave()
    {
        AutoRooms saved = await SaveAsync(Input());

        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.PartyRooms.SingleAsync(x => x.Id == _two)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        AutoRooms rooms = await GetAsync();
        CollectionAssert.AreEqual(new[] { new AutoRoomOption(_one, One), new AutoRoomOption(_two, Two, Removed: true) }, rooms.Rooms);

        AutoRooms again = await SaveAsync(new AutoRoomsInput(true, 30, rooms.Rules));
        CollectionAssert.AreEqual(new[] { _one }, again.Rules[1].RoomIds);
        Assert.AreEqual(1, again.Rooms.Count);
        Assert.AreEqual(saved.Rules[1].Id, again.Rules[1].Id);
    }

    [TestMethod]
    public async Task Save_ChecksEachRule()
    {
        async Task FailsAsync(string message, int clear, params AutoRoomRule[] rules)
        {
            Result<AutoRooms> result = await Service().SaveAsync(Admin, _location.Id, new AutoRoomsInput(true, clear, [.. rules]), ActingUser);
            Assert.IsFalse(result.IsSuccess);
            StringAssert.Contains(result.Error, message);
            Assert.IsFalse((await GetAsync()).IsOn);
        }

        await FailsAsync("Rule 1: Enter at least one word", 30, Laser(" , "), Others());
        await FailsAsync("Rule 2: Choose at least one room", 30, Laser(), Others() with { RoomIds = [Guid.NewGuid()] });
        await FailsAsync("200", 30, Laser(new string('x', 201)), Others());
        await FailsAsync("after arrival", 30, Laser() with { FromMinutes = -1 }, Others());
        await FailsAsync("length", 30, Laser() with { ForMinutes = 0 }, Others());
        await FailsAsync("clear a room", -1, Laser(), Others());
        await FailsAsync("last rule", 30, Others(), Laser());
        await FailsAsync("last rule", 30);
    }

    [TestMethod]
    public async Task OnlyAnAdminOfThatCompany_CanSeeOrChangeThem()
    {
        foreach (LocationScope scope in new[] { SchedulingTestHelpers.ManagerScopeFor(_location), Admin with { CompanyId = _location.CompanyId + 1 } })
        {
            Assert.IsFalse((await Service().GetAsync(scope, _location.Id)).IsSuccess);
            Assert.IsFalse((await Service().PreviewAsync(scope, _location.Id, Input())).IsSuccess);
            Assert.IsFalse((await Service().SaveAsync(scope, _location.Id, Input(), ActingUser)).IsSuccess);
        }
    }

    private PartyRoomService Rooms() => new(SchedulingTestHelpers.GetFactory(_options), roomAssigner: Assigner(), timeProvider: TimeProvider.System);

    private async Task<List<AutoRoomChange>> PreviewSizeAsync(Guid room, int? size)
    {
        Result<List<AutoRoomChange>> result = await Rooms().PreviewSizeAsync(SchedulingTestHelpers.ManagerScopeFor(_location), room, size);
        Assert.IsTrue(result.IsSuccess, result.Error);

        return result.Data!;
    }

    private async Task ResizeAsync(Guid room, string name, int? size)
    {
        Result<PartyRoom> result = await Rooms().UpdateRoomAsync(SchedulingTestHelpers.ManagerScopeFor(_location), room, name, size, ActingUser);
        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    [TestMethod]
    public async Task ChangingARoomsSize_MovesBookedParties_AsThePreviewSaid()
    {
        AutoRoomRule others = Others() with { RoomIds = [_one, _two] };
        Guid play = await BookedAsync("Play", 10, children: 30);
        Guid laser = await BookedAsync("Laser", 10, children: 10);
        Guid picked = await BookedAsync("Play", 15, One, PartyRoomSource.Person, children: 30);
        await SaveAsync(Input(includeBooked: true, WholeVenue("shoot"), Laser(), others));
        Assert.AreEqual(One, await RoomAsync(play));

        List<AutoRoomChange> changes = await PreviewSizeAsync(_one, 20);

        CollectionAssert.AreEquivalent(new[] { (play, One, Two, 30), (laser, Two, One, 10) }, changes.Select(x => (x.Id, x.From, x.To, x.Children)).ToArray());
        Assert.AreEqual(One, await RoomAsync(play), "a preview changes nothing");
        Assert.IsNull((await Rooms().GetRoomAsync(Admin, _one)).Data!.MaxChildren);

        await ResizeAsync(_one, "Small room", 20);

        Assert.AreEqual(Two, await RoomAsync(play));
        Assert.AreEqual("Small room", await RoomAsync(laser), "a new name and size are saved together");
        Assert.AreEqual("Small room", await RoomAsync(picked), "a person's choice stays");
        Assert.AreEqual(0, (await PreviewSizeAsync(_one, 20)).Count);
        Assert.AreEqual(2, (await PreviewSizeAsync(_one, null)).Count);
    }

    [TestMethod]
    public async Task ChangingARoomsSize_MovesNobody_WithTheRulesOffOrForNewBookingsOnly()
    {
        AutoRoomRule others = Others() with { RoomIds = [_one, _two] };
        Guid play = await BookedAsync("Play", 10, children: 30);
        await SaveAsync(Input(includeBooked: true, others));
        await SaveAsync(Input(includeBooked: false, others));

        Assert.AreEqual(0, (await PreviewSizeAsync(_one, 20)).Count);
        await ResizeAsync(_one, One, 20);
        Assert.AreEqual(One, await RoomAsync(play));

        await SaveAsync(new AutoRoomsInput(false, 30, []));
        Assert.AreEqual(0, (await PreviewSizeAsync(_one, 25)).Count);
        await ResizeAsync(_one, One, 25);
        Assert.AreEqual(One, await RoomAsync(play));
    }

    [TestMethod]
    public async Task PreviewSize_IsRefusedForAnotherLocation_AndASizeThatMakesNoSense()
    {
        LocationScope elsewhere = SchedulingTestHelpers.ManagerScopeFor(_location) with { LocationId = _location.Id + 1 };

        Assert.IsFalse((await Rooms().PreviewSizeAsync(elsewhere, _one, 20)).IsSuccess);
        Assert.IsFalse((await Rooms().PreviewSizeAsync(Admin, Guid.NewGuid(), 20)).IsSuccess);
        Assert.IsFalse((await Rooms().PreviewSizeAsync(Admin, _one, 0)).IsSuccess);
    }
}
