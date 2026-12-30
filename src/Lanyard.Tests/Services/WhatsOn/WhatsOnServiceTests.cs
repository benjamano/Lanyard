using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.VideoStreaming;
using Lanyard.Application.Services.WhatsOn;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.WhatsOn;

[TestClass]
public class WhatsOnServiceTests
{
    // Saturday 14 March 2026, before the clocks change, so venue-local time equals UTC.
    private static readonly DateOnly Day = new(2026, 3, 14);

    private static WhatsOnService GetService(DbContextOptions<ApplicationDbContext> options, params IWhatsOnSource[] sources) =>
        new(SchedulingTestHelpers.GetFactory(options), sources, new KioskPlaceService(SchedulingTestHelpers.GetFactory(options), Tokens()), NullLogger<WhatsOnService>.Instance);

    private static readonly Guid KioskId = Guid.NewGuid();
    private const string GoodToken = "good";

    private static IVideoStreamTokenService Tokens()
    {
        Mock<IVideoStreamTokenService> tokens = new();
        tokens.Setup(x => x.ValidateViewerToken(It.IsAny<Guid>(), It.IsAny<string?>()))
            .Returns((Guid clientId, string? token) => clientId == KioskId && token == GoodToken);

        return tokens.Object;
    }

    private static IWhatsOnSource Source(params WhatsOnItem[] items)
    {
        Mock<IWhatsOnSource> mock = new();
        mock.Setup(x => x.GetItemsAsync(It.IsAny<LocationScope>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>()))
            .ReturnsAsync(Result<List<WhatsOnItem>>.Ok(items.ToList()));

        return mock.Object;
    }

    private static WhatsOnItem Item(DateTime startUtc, int children = 10, bool cancelled = false, PartyPaymentStatus? payment = PartyPaymentStatus.Unpaid,
        decimal? balance = null, PartyMenuType? menu = PartyMenuType.Hot, int? adults = null, bool provisional = false) => new()
        {
            Kind = WhatsOnKind.Party,
            Id = Guid.NewGuid(),
            Title = "Party",
            StartUtc = startUtc,
            EndUtc = startUtc.AddHours(2),
            Children = children,
            Adults = adults,
            IsCancelled = cancelled,
            PaymentStatus = payment,
            BalanceDue = balance,
            MenuType = menu,
            IsProvisional = provisional
        };

    [TestMethod]
    public async Task GetRangeAsync_BucketsByVenueLocalDayAcrossTheClockChange_AndIncludesEmptyDays()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        // The clocks go back on Sunday 25 October 2026. 23:30 BST on the Saturday is 22:30 UTC
        // the same day; 00:30 BST on the Sunday is 23:30 UTC on the Saturday.
        DateOnly saturday = new(2026, 10, 24);
        WhatsOnItem lateSaturday = Item(RotaTime.ToUtc(saturday, new TimeOnly(23, 30)));
        WhatsOnItem earlySunday = Item(RotaTime.ToUtc(saturday.AddDays(1), new TimeOnly(0, 30)));

        Result<WhatsOnRange> result = await GetService(options, Source(lateSaturday, earlySunday))
            .GetRangeAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id, saturday, saturday.AddDays(2));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(3, result.Data!.Days.Count, "Every day in the range, busy or not.");
        CollectionAssert.AreEqual(new[] { lateSaturday.Id }, result.Data.Days[0].Items.Select(x => x.Id).ToArray());
        CollectionAssert.AreEqual(new[] { earlySunday.Id }, result.Data.Days[1].Items.Select(x => x.Id).ToArray());
        Assert.AreEqual(0, result.Data.Days[2].Items.Count);
        Assert.AreEqual(WhatsOnTotals.Empty, result.Data.Days[2].Totals);
    }

    private static BookedSession Session(Location location, DateTime startUtc, int? adults = 48, int? places = 300, bool active = true) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = location.CompanyId,
        LocationId = location.Id,
        ExternalSource = "JustStepOnline",
        Name = "Open play",
        StartUtc = startUtc,
        EndUtc = startUtc.AddHours(3),
        Bookings = 42,
        Children = 71,
        Adults = adults,
        Places = places,
        IsActive = active
    };

    [TestMethod]
    public async Task GetRangeAsync_HasBookedSessions_ApartFromTheParties()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        DateTime start = RotaTime.ToUtc(Day, new TimeOnly(10, 0));

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.BookedSessions.AddRange(Session(location, start.AddHours(4)), Session(location, start), Session(location, start.AddDays(1)),
                Session(location, start.AddHours(1), active: false));
            await ctx.SaveChangesAsync();
        }

        WhatsOnRange range = (await GetService(options, Source(Item(start, children: 10))).GetRangeAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id, Day, Day.AddDays(2))).Data!;

        CollectionAssert.AreEqual(new[] { start, start.AddHours(4) }, range.Days[0].Sessions.Select(x => x.StartUtc).ToArray());
        CollectionAssert.AreEqual(new[] { 2, 1, 0 }, range.Days.Select(x => x.Sessions.Count).ToArray());
        Assert.AreEqual((119, 181), (range.Days[0].Sessions[0].Booked, range.Days[0].Sessions[0].PlacesLeft));
        Assert.AreEqual(10, range.Totals.Children, "Party guests only.");
    }

    [TestMethod]
    public async Task GetRangeAsync_PartiesSwitchedOff_HasNoSessions()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.BookedSessions.Add(Session(location, RotaTime.ToUtc(Day, new TimeOnly(10, 0))));
            (await ctx.LocationFeatureSettings.SingleAsync(x => x.LocationId == location.Id && x.Feature == CompanyFeature.Parties)).IsEnabled = false;
            await ctx.SaveChangesAsync();
        }

        Result<WhatsOnRange> result = await GetService(options).GetRangeAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id, Day, Day);

        Assert.AreEqual(0, result.Data!.Days.Single().Sessions.Count);
    }

    // Places can't be worked out from the children alone.
    [TestMethod]
    public void Session_AdultsNotKnown_DoesntSayHowManyPlacesAreLeft()
    {
        Assert.IsNull(new WhatsOnSession(Guid.NewGuid(), "Open play", DateTime.UtcNow, DateTime.UtcNow, 42, 71, null, 300).PlacesLeft);
    }

    [TestMethod]
    public async Task ScreensNobodyIsSignedInTo_NeverGetSessions()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.BookedSessions.Add(Session(location, RotaTime.ToUtc(Day, new TimeOnly(10, 0))));
            await ctx.SaveChangesAsync();
        }

        WhatsOnService service = GetService(options);
        Result<WhatsOnDay> signedOut = await service.GetDashboardDayAsync(null, company.Id, location.Id, Day);
        Result<WhatsOnDay> kiosk = await service.GetKioskDayAsync(new WhatsOnScreen(Guid.NewGuid(), KioskId, GoodToken, StaffMaySee: true), company.Id, location.Id, Day);

        Assert.AreEqual(0, signedOut.Data!.Sessions.Count);
        Assert.AreEqual(0, kiosk.Data!.Sessions.Count);
    }

    [TestMethod]
    public async Task GetRangeAsync_TotalsSkipCancelledEntries()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        DateTime ten = RotaTime.ToUtc(Day, new TimeOnly(10, 0));

        Result<WhatsOnRange> result = await GetService(options, Source(
                Item(ten, children: 12, adults: 4, payment: PartyPaymentStatus.DepositPaid, balance: 150m, menu: PartyMenuType.Hot),
                Item(ten.AddHours(1), children: 8, payment: PartyPaymentStatus.PaidInFull, balance: 0m, menu: PartyMenuType.Cold, provisional: true),
                Item(ten.AddHours(3), children: 30, menu: null, payment: PartyPaymentStatus.Unpaid),
                Item(ten.AddHours(4), children: 99, adults: 9, cancelled: true, balance: 500m)))
            .GetRangeAsync(SchedulingTestHelpers.AdminScope, location.Id, Day, Day, includeCancelled: true);

        Assert.IsTrue(result.IsSuccess, result.Error);
        WhatsOnDay day = result.Data!.Days.Single();
        Assert.AreEqual(4, day.Items.Count, "Cancelled entries are still listed when asked for.");
        Assert.AreEqual(new WhatsOnTotals(Items: 3, Children: 50, Adults: 4, HotFood: 1, ColdFood: 1, Unpaid: 2, BalanceDue: 150m, Provisional: 1), day.Totals);
        Assert.AreEqual(day.Totals, result.Data.Totals);
    }

    [TestMethod]
    public async Task GetRangeAsync_AFailingSourceBecomesAWarning_AndTheRestStillShows()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        Mock<IWhatsOnSource> failing = new();
        failing.Setup(x => x.GetItemsAsync(It.IsAny<LocationScope>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>()))
            .ReturnsAsync(Result<List<WhatsOnItem>>.Fail("Bookings couldn't be loaded."));

        WhatsOnItem party = Item(RotaTime.ToUtc(Day, new TimeOnly(10, 0)));

        Result<WhatsOnRange> result = await GetService(options, failing.Object, Source(party))
            .GetRangeAsync(SchedulingTestHelpers.AdminScope, location.Id, Day, Day);

        Assert.IsTrue(result.IsSuccess, result.Error);
        CollectionAssert.AreEqual(new[] { "Bookings couldn't be loaded." }, result.Data!.Warnings);
        Assert.AreEqual(party.Id, result.Data.Days.Single().Items.Single().Id);
    }

    [TestMethod]
    public async Task GetRangeAsync_RefusesAManagerAtAnotherLocation_AndAnOverlongRange()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (_, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other", "Elsewhere");

        WhatsOnService service = GetService(options, Source());

        Result<WhatsOnRange> otherLocation = await service.GetRangeAsync(SchedulingTestHelpers.ManagerScopeFor(location), other.Id, Day, Day);
        Result<WhatsOnRange> staff = await service.GetRangeAsync(SchedulingTestHelpers.StaffScopeFor(location), location.Id, Day, Day);
        Result<WhatsOnRange> tooLong = await service.GetRangeAsync(SchedulingTestHelpers.AdminScope, location.Id, Day, Day.AddDays(WhatsOnService.MaxDays));
        Result<WhatsOnRange> backwards = await service.GetRangeAsync(SchedulingTestHelpers.AdminScope, location.Id, Day, Day.AddDays(-1));

        Assert.IsFalse(otherLocation.IsSuccess);
        Assert.IsFalse(staff.IsSuccess, "Plain staff don't get What's on.");
        Assert.IsFalse(tooLong.IsSuccess);
        Assert.IsFalse(backwards.IsSuccess);
    }

    [TestMethod]
    public async Task GetDashboardDayAsync_LoadsTheDayForTheDashboardsCompany_WithAScopeTheSourcesAccept()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);

        WhatsOnItem party = Item(RotaTime.ToUtc(Day, new TimeOnly(10, 0)));
        LocationScope? seen = null;

        Mock<IWhatsOnSource> source = new();
        source.Setup(x => x.GetItemsAsync(It.IsAny<LocationScope>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>()))
            .Callback<LocationScope, int, int, DateOnly, DateOnly, bool>((scope, _, _, _, _, _) => seen = scope)
            .ReturnsAsync(Result<List<WhatsOnItem>>.Ok([party]));

        Result<WhatsOnDay> result = await GetService(options, source.Object).GetDashboardDayAsync(null, company.Id, location.Id, Day);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(Day, result.Data!.Date);
        Assert.AreEqual(party.Id, result.Data.Items.Single().Id);
        Assert.IsNotNull(seen);
        Assert.IsTrue(seen.IsAdmin, "The sources check the scope, so the dashboard read must pass it.");
        Assert.AreEqual(company.Id, seen.CompanyId);
    }

    [TestMethod]
    public async Task GetDashboardDayAsync_RefusesALocationFromAnotherCompany_OrOneThatsClosed()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other", "Elsewhere");

        await using (ApplicationDbContext ctx = new(options))
        {
            Location closed = new() { CompanyId = company.Id, Name = "Closed", IsActive = false };
            ctx.Locations.Add(closed);
            await ctx.SaveChangesAsync();

            WhatsOnService service = GetService(options, Source());

            Assert.IsFalse((await service.GetDashboardDayAsync(null, company.Id, other.Id, Day)).IsSuccess, "Another company's location.");
            Assert.IsFalse((await service.GetDashboardDayAsync(null, company.Id, closed.Id, Day)).IsSuccess, "An inactive location.");
            Assert.IsFalse((await service.GetDashboardDayAsync(null, company.Id, 999_999, Day)).IsSuccess, "A missing location.");
            Assert.IsTrue((await service.GetDashboardDayAsync(null, company.Id, location.Id, Day)).IsSuccess);
        }
    }

    // What a kiosk is sent for one birthday and one private hire, both with everything filled in.
    private static async Task<WhatsOnDay> LoadForAsync(Func<Location, LocationScope?> viewer, bool showNames)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(options, location, "Amy");
        DateTime ten = RotaTime.ToUtc(Day, new TimeOnly(10, 0));

        await using (ApplicationDbContext ctx = new(options))
        {
            (await ctx.Companies.SingleAsync(x => x.Id == company.Id)).ShowPartyNamesOnScreens = showNames;
            ctx.Shifts.Add(new Shift { LocationId = location.Id, UserId = amy.Id, CreateByUserId = amy.Id, StartUtc = ten, EndUtc = ten.AddHours(6), PublishedDateUtc = ten.AddDays(-7), IsActive = true });
            await ctx.SaveChangesAsync();
        }

        PartyBooking birthday = Booking(ten, "Play + Laser");
        birthday.ChildName = "Zebedee Quill";
        birthday.ChildAgeTurning = 97;
        PartyBooking hire = Booking(ten.AddHours(3), string.Empty);
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;

        Result<WhatsOnDay> result = await GetService(options, Source(PartyWhatsOnSource.ToItem(birthday), PartyWhatsOnSource.ToItem(hire)))
            .GetDashboardDayAsync(viewer(location), company.Id, location.Id, Day);

        Assert.IsTrue(result.IsSuccess, result.Error);
        return result.Data!;
    }

    private static PartyBooking Booking(DateTime startUtc, string partyType) => new()
    {
        // Not random: a random id can happen to contain the age the tests look for.
        Id = new Guid(startUtc.Hour, 0, 0, new byte[8]),
        CompanyId = 1,
        LocationId = 1,
        ChildName = string.Empty,
        ContactName = "Marguerite Quill",
        PartyType = partyType,
        Room = "Party room 1",
        StartUtc = startUtc,
        EndUtc = startUtc.AddHours(2),
        ExpectedChildren = 12,
        ExpectedAdults = 53,
        AllergyNotes = "Sesame",
        DepositPaidUtc = startUtc.AddDays(-9),
        EatTimeUtc = startUtc.AddHours(1),
        PartyHost = new UserProfile { FirstName = "Hostina", LastName = "Smith" }
    };

    // The whole day as text, so a name in any field fails, including one added later.
    private static void AssertNeverSends(WhatsOnDay day, params string[] secrets)
    {
        string sent = JsonSerializer.Serialize(day);

        foreach (string secret in secrets)
        {
            Assert.IsFalse(sent.Contains(secret, StringComparison.OrdinalIgnoreCase), $"'{secret}' was sent to a signed-out screen: {sent}");
        }
    }

    // The setting lets shows name the birthday child. It doesn't reach this card.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GetDashboardDayAsync_SignedOut_SendsOnlyTypeTimeAndRoom_WhateverTheNamesSetting(bool showNames)
    {
        WhatsOnDay day = await LoadForAsync(_ => null, showNames);

        AssertNeverSends(day, "Zebedee", "Quill", "97", "Marguerite", "Hostina", "Sesame", "Amy", "/manage/", "53");
        CollectionAssert.AreEqual(new[] { "Play + Laser", "Private hire" }, day.Items.Select(x => x.Title).ToArray());
        Assert.AreEqual("Party room 1", day.Items[0].Room);
        Assert.AreEqual(RotaTime.ToUtc(Day, new TimeOnly(10, 0)), day.Items[0].StartUtc);
        Assert.IsTrue(day.Items.All(x => x.Children == 0 && x.PaymentStatus is null), "Head counts and payments aren't for a public screen.");
        Assert.AreEqual((2, 24, 1), (day.Totals.Items, day.Totals.Children, day.StaffCount), "The day's head counts name nobody.");
        Assert.AreEqual(0, day.Totals.Unpaid);
        Assert.IsTrue(day.IsPublic);
    }

    [TestMethod]
    public async Task GetDashboardDayAsync_SignedInStaff_StillGetTheFullTitles()
    {
        WhatsOnDay day = await LoadForAsync(SchedulingTestHelpers.StaffScopeFor, showNames: false);

        Assert.IsFalse(day.IsPublic);
        CollectionAssert.AreEqual(new[] { "Zebedee Quill, turning 97", "Private hire \u00b7 Marguerite Quill" }, day.Items.Select(x => x.Title).ToArray());
        Assert.AreEqual(12, day.Items[0].Children);
        Assert.AreEqual(1, day.StaffCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GetDashboardDayAsync_SomebodyFromAnotherCompany_CountsAsSignedOut(bool isAdmin)
    {
        WhatsOnDay day = await LoadForAsync(x => new LocationScope(isAdmin, x.Id + 100, x.CompanyId + 100, "Elsewhere", IsManager: true), showNames: false);

        Assert.IsTrue(day.IsPublic);
        AssertNeverSends(day, "Zebedee", "Marguerite");
    }

    [TestMethod]
    public async Task GetDashboardDayAsync_AnAdminSignedInWithoutALocation_StillGetsTheFullTitles()
    {
        WhatsOnDay day = await LoadForAsync(_ => SchedulingTestHelpers.AdminScope, showNames: false);

        Assert.IsFalse(day.IsPublic);
        StringAssert.Contains(day.Items[0].Title, "Zebedee");
    }

    // A kiosk that may show names, unless the test changes something about it. The company has two
    // locations, so none can be assumed.
    private static async Task<WhatsOnDay> LoadForKioskAsync(
        Action<WhatsOnTodayWidget, Dashboard, Client, Location>? change = null, string? token = GoodToken, bool oneLocation = false, bool staffMaySee = true)
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        Location second = new() { CompanyId = company.Id, Name = "Second", IsActive = !oneLocation };
        Dashboard dashboard = new() { Id = Guid.NewGuid(), Name = "Front desk", IsActive = true, CompanyId = company.Id };
        WhatsOnTodayWidget widget = new() { Id = Guid.NewGuid(), DashboardId = dashboard.Id, LocationId = location.Id, ShowNames = true, IsActive = true };
        Client kiosk = new() { Id = KioskId, Name = "Laser PC", CompanyId = company.Id, LocationId = location.Id };

        await using (ApplicationDbContext ctx = new(options))
        {
            ctx.Locations.Add(second);
            await ctx.SaveChangesAsync();
            change?.Invoke(widget, dashboard, kiosk, second);
            ctx.AddRange(dashboard, widget, kiosk);
            await ctx.SaveChangesAsync();
        }

        DateTime ten = RotaTime.ToUtc(Day, new TimeOnly(10, 0));
        PartyBooking birthday = Booking(ten, "Play + Laser");
        birthday.ChildName = "Zebedee Quill";
        birthday.ChildAgeTurning = 97;
        PartyBooking hire = Booking(ten.AddHours(3), string.Empty);
        hire.ChildName = "Zebedee Quill";
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;

        Result<WhatsOnDay> result = await GetService(options, Source(PartyWhatsOnSource.ToItem(birthday), PartyWhatsOnSource.ToItem(hire)))
            .GetKioskDayAsync(new WhatsOnScreen(widget.Id, KioskId, token, staffMaySee), company.Id, location.Id, Day);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsTrue(result.Data!.IsPublic);
        AssertNeverSends(result.Data, "Quill", "97", "Marguerite", "Hostina", "Sesame", "/manage/", "53");

        return result.Data;
    }

    [TestMethod]
    public async Task GetKioskDayAsync_AddsOnlyTheChildsFirstName_WhenTheWidgetSaysSo()
    {
        WhatsOnDay day = await LoadForKioskAsync();

        CollectionAssert.AreEqual(new[] { "Zebedee", "Private hire" }, day.Items.Select(x => x.Title).ToArray());
        Assert.AreEqual("Play + Laser", day.Items[0].Subtitle);
        Assert.AreEqual("Party room 1", day.Items[0].Room);
    }

    [TestMethod]
    public async Task GetKioskDayAsync_NeedsNoLocationsSet_WhenTheCompanyHasOnlyOne()
    {
        WhatsOnDay day = await LoadForKioskAsync((widget, _, kiosk, _) => (widget.LocationId, kiosk.LocationId) = (null, null), oneLocation: true);

        Assert.AreEqual("Zebedee", day.Items[0].Title);
    }

    [TestMethod]
    public async Task GetKioskDayAsync_NeverNamesAnyone_OtherwiseOrWhenInDoubt()
    {
        (string Why, Action<WhatsOnTodayWidget, Dashboard, Client, Location> Change)[] cases =
        [
            ("nobody has chosen", (widget, _, _, _) => widget.ShowNames = null),
            ("names are off", (widget, _, _, _) => widget.ShowNames = false),
            ("the widget was removed", (widget, _, _, _) => widget.IsActive = false),
            ("the dashboard was deleted", (_, dashboard, _, _) => dashboard.IsActive = false),
            ("the dashboard is another company's", (_, dashboard, _, _) => dashboard.CompanyId += 100),
            ("the kiosk is another company's", (_, _, kiosk, _) => kiosk.CompanyId += 100),
            ("the kiosk is at another location", (_, _, kiosk, second) => kiosk.LocationId = second.Id),
            ("the kiosk has no location", (_, _, kiosk, _) => kiosk.LocationId = null),
            ("the widget is for another location", (widget, _, _, second) => widget.LocationId = second.Id),
            ("the widget has no location", (widget, _, _, _) => widget.LocationId = null)
        ];

        foreach ((string why, Action<WhatsOnTodayWidget, Dashboard, Client, Location> change) in cases)
        {
            Assert.AreEqual("Play + Laser", (await LoadForKioskAsync(change)).Items[0].Title, $"Named a child although {why}.");
        }

        Assert.AreEqual("Play + Laser", (await LoadForKioskAsync(token: null)).Items[0].Title, "Named a child to a screen with no kiosk token.");
        Assert.AreEqual("Play + Laser", (await LoadForKioskAsync(token: "guess")).Items[0].Title, "Named a child to a screen with a wrong token.");
        Assert.AreEqual("Play + Laser", (await LoadForKioskAsync(staffMaySee: false)).Items[0].Title, "Named a child before anybody had signed in.");
    }

    [TestMethod]
    [DataRow("Amy Smith & Ben Jones", "Amy & Ben")]
    [DataRow("Smith, Amy", "Play + Laser")]
    [DataRow("Mrs Smith", "Play + Laser")]
    [DataRow("  ", "Play + Laser")]
    [DataRow(null, "Play + Laser")]
    public void PublicWhatsOn_ShowsThePartyType_WhenTheFirstNameIsntClear(string? childName, string title)
    {
        WhatsOnItem party = Item(RotaTime.ToUtc(Day, new TimeOnly(10, 0))) with { ChildName = childName, Subtitle = "Play + Laser" };
        WhatsOnItem sent = PublicWhatsOn.For(new WhatsOnDay(Day, [party], [], WhatsOnTotals.Empty), showNames: true).Items.Single();

        Assert.AreEqual(title, sent.Title);
        Assert.AreEqual(title, sent.ShortTitle);
        Assert.IsNull(sent.ChildName);
    }

    // The Arena screen leaves out cancelled and unconfirmed parties, so it has to be told.
    [TestMethod]
    public void PublicWhatsOn_KeepsWhatTheArenaScreenChoosesBy()
    {
        WhatsOnItem party = Item(RotaTime.ToUtc(Day, new TimeOnly(10, 0)), cancelled: true, provisional: true) with { CountsGuests = true };
        WhatsOnItem sent = PublicWhatsOn.For(new WhatsOnDay(Day, [party], [], WhatsOnTotals.Empty)).Items.Single();

        Assert.IsTrue(sent is { IsCancelled: true, IsProvisional: true, CountsGuests: true });
        Assert.AreEqual(party.EndUtc, sent.EndUtc);
    }

    [TestMethod]
    public async Task GetRangeAsync_ListsOnlyPublishedStaffedShifts_AsTheyWerePublished()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(options);
        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(options, location, "Amy");
        UserProfile ben = await SchedulingTestHelpers.SeedUserAsync(options, location, "Ben");
        UserProfile cal = await SchedulingTestHelpers.SeedUserAsync(options, location, "Cal");
        StaffPosition host = await SchedulingTestHelpers.SeedPositionAsync(options, company, "Party Host");

        DateTime nine = RotaTime.ToUtc(Day, new TimeOnly(9, 0));

        await using (ApplicationDbContext ctx = new(options))
        {
            // Published 09:00-17:00 as Party Host, since moved to 12:00-20:00 in a draft the person hasn't been told about.
            Shift published = NewShift(location, amy.Id, nine.AddHours(3), nine.AddHours(11));
            published.PublishedDateUtc = nine.AddDays(-7);
            published.PublishedStartUtc = nine;
            published.PublishedEndUtc = nine.AddHours(8);
            published.PublishedStaffPositionId = host.Id;
            published.UpdateDate = nine.AddDays(-1);

            // A draft nobody's been told about.
            Shift draft = NewShift(location, ben.Id, nine, nine.AddHours(4));

            // Published, then removed and the person told.
            Shift removed = NewShift(location, cal.Id, nine, nine.AddHours(4));
            removed.MarkPublished(nine.AddDays(-7), "manager");
            removed.IsActive = false;

            // Published open shift: nobody on it.
            Shift open = NewShift(location, null, nine, nine.AddHours(4));
            open.MarkPublished(nine.AddDays(-7), "manager");

            ctx.Shifts.AddRange(published, draft, removed, open);
            await ctx.SaveChangesAsync();
        }

        Result<WhatsOnRange> result = await GetService(options, Source())
            .GetRangeAsync(SchedulingTestHelpers.ManagerScopeFor(location), location.Id, Day, Day);

        Assert.IsTrue(result.IsSuccess, result.Error);
        WhatsOnStaff only = result.Data!.Days.Single().Staff.Single();
        Assert.AreEqual(amy.Id, only.UserId);
        Assert.AreEqual("Amy Tester", only.Name);
        Assert.AreEqual("Party Host", only.Position);
        Assert.AreEqual(nine, only.StartUtc, "Shown as last published, not as the unpublished draft.");
        Assert.AreEqual(nine.AddHours(8), only.EndUtc);
    }

    private static Shift NewShift(Location location, string? userId, DateTime startUtc, DateTime endUtc) => new()
    {
        Id = Guid.NewGuid(),
        LocationId = location.Id,
        UserId = userId,
        StartUtc = startUtc,
        EndUtc = endUtc,
        CreateDate = startUtc.AddDays(-14),
        CreateByUserId = "manager"
    };
}
