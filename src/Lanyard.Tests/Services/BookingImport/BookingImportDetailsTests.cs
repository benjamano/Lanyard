using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Locations;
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
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.BookingImport;

// What comes in with a party when it's switched on: the kind of hire, the food, the contact's email and
// the request the customer typed. The request has limits of its own, one test for each.
[TestClass]
public class BookingImportDetailsTests
{
    private const string Hire = "Play & Inflatable Exclusive Hire";
    private const string Typed = "Peanut allergy, please ring me first";
    private const string User = "manager-1";

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Company _company = null!;
    private Location _location = null!;
    private BookingImportService _service = null!;
    private readonly Mock<IJustStepClient> _client = new();
    private readonly Mock<IOperationsAlertWriter> _alerts = new();
    private readonly List<string> _log = [];
    private readonly Clock _clock = new() { Now = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero) };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Protector : IDataProtector, IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }

    private sealed class ListLogger(List<string> lines) : ILogger<BookingImportService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception) + exception);
    }

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        (_company, _location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(_options);
        _alerts.Setup(a => a.RaiseAsync(It.IsAny<OperationsAlertRaise>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result<OperationsAlertRaiseOutcome>.Ok(OperationsAlertRaiseOutcome.Created));
        _alerts.Setup(a => a.ResolveAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result<bool>.Ok(true));
        _service = new(factory, factory, _client.Object, _alerts.Object, new Protector(), _clock, new ListLogger(_log));

        Result<BookingImportSettingsView> saved = await _service.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(_location.Id, true, "venue@example.com", "secret-password", 1, 7, 23), User);
        Assert.IsTrue(saved.IsSuccess, saved.Error);
    }

    private readonly Dictionary<string, DateTime> _booked = [];
    private readonly List<(DateOnly From, DateOnly To)> _bookedAsked = [];
    private DateOnly _bookedFailsFrom = DateOnly.MaxValue;

    private TimeSpan _readingTakes;

    private ExternalBookingDto Booking(string reference = "8388", int inDays = 30, string type = "Play Party", ImportedPartyFood? food = null, string? request = null, string? email = null) =>
        new(reference, DateOnly.FromDateTime(_clock.Now.UtcDateTime).AddDays(inDays), new TimeOnly(11, 30), new TimeOnly(13, 30), type,
            "Alex Carter", "07700900001", "Robin", new DateOnly(2020, 1, 1), 10, 180m, 50m, 130m, false)
        { Food = food, Request = request, ContactEmail = email };

    private async Task ChooseAsync(bool hires = false, bool food = false, bool requests = false, bool email = false, PrivateHireKind? hireAs = null)
    {
        Result<BookingImportChoicesView> saved = await _service.SaveChoicesAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportChoicesInput(_location.Id, hires, food, requests, email, false, hires ? [new BookingImportTypeInput(Hire, hireAs)] : []), User);
        Assert.IsTrue(saved.IsSuccess, saved.Error);
    }

    private async Task<BookingImportRunView> ImportAsync(params ExternalBookingDto[] bookings)
    {
        _client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => _clock.Now += _readingTakes)
            .ReturnsAsync(Result<IReadOnlyList<ExternalBookingDto>>.Ok(bookings));
        _client.Setup(c => c.FetchBookedDatesAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .Callback((JustStepVisit _, DateOnly from, DateOnly to, CancellationToken _) => _bookedAsked.Add((from, to)))
            .ReturnsAsync((JustStepVisit _, DateOnly from, DateOnly _, CancellationToken _) => _booked.Count > 0 && from < _bookedFailsFrom ? Result<IReadOnlyDictionary<string, DateTime>>.Ok(_booked) : Result<IReadOnlyDictionary<string, DateTime>>.Fail("Down"));
        return await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);
    }

    private async Task<PartyBooking> PartyAsync()
    {
        await using ApplicationDbContext ctx = new(_options);
        return await ctx.PartyBookings.AsNoTracking().SingleAsync();
    }

    private async Task ChangeAsync(Action<PartyBooking> change)
    {
        await using ApplicationDbContext ctx = new(_options);
        change(await ctx.PartyBookings.SingleAsync());
        await ctx.SaveChangesAsync();
    }

    private async Task<PartyBookingRequest?> RequestAsync()
    {
        await using ApplicationDbContext ctx = new(_options);
        return await ctx.PartyBookingRequests.AsNoTracking().SingleOrDefaultAsync();
    }

    private LocationScope ManagerAt(int locationId) => new(false, locationId, _company.Id, "Venue", IsManager: true);

    private PartyRequestService Requests() => new(SchedulingTestHelpers.GetFactory(_options), _clock);

    [TestMethod]
    public async Task Everything_IsOffUntilSwitchedOn()
    {
        await ImportAsync(Booking(type: Hire, food: ImportedPartyFood.Cold, request: Typed, email: "alex@example.com"));

        PartyBooking party = await PartyAsync();
        Assert.IsNull(party.HireKind);
        Assert.AreEqual(PartyMenuType.Hot, party.MenuType);
        Assert.IsNull(party.ContactEmail);
        Assert.IsNull(await RequestAsync());
        _client.Verify(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    // A form compares it with when the parent confirmed, which can be while Just Step is being read.
    [TestMethod]
    public async Task AChangedParty_SaysWhenItWasSaved_NotWhenTheRunBegan()
    {
        await ImportAsync(Booking());
        _readingTakes = TimeSpan.FromSeconds(40);

        await ImportAsync(Booking(inDays: 31));

        Assert.AreEqual(_clock.Now.UtcDateTime, (await PartyAsync()).UpdateDate);
    }

    // In summer, so venue time is an hour ahead.
    [TestMethod]
    public async Task BookedDate_IsReadOnceAndNotCountedAsAChange()
    {
        BookingImportRunView first = await ImportAsync(Booking());
        Assert.AreEqual(BookingImportRunStatus.Success, first.Status, "The parties are in, even without it.");
        Assert.IsNull((await PartyAsync()).ExternalBookedAtUtc);

        _booked["8388"] = new DateTime(2026, 7, 4, 21, 15, 30);
        BookingImportRunView second = await ImportAsync(Booking());
        await ImportAsync(Booking());

        PartyBooking party = await PartyAsync();
        Assert.AreEqual(new DateTime(2026, 7, 4, 20, 15, 30), party.ExternalBookedAtUtc);
        Assert.IsNull(party.UpdateDate);
        Assert.AreEqual((BookingImportRunStatus.NoChanges, 0), (second.Status, second.Updated));
        Assert.AreEqual(2, _bookedAsked.Count, "Nothing is left to look up the third time.");
    }

    [TestMethod]
    public async Task BookedDate_JustStepHasNone_IsTriedAgainAWeekLater()
    {
        _booked["1"] = new DateTime(2027, 1, 5, 10, 0, 0);
        await ImportAsync(Booking());
        await ImportAsync(Booking());
        Assert.AreEqual(1, _bookedAsked.Count);

        _clock.Now = _clock.Now.AddDays(8);
        await ImportAsync(Booking());
        Assert.AreEqual(2, _bookedAsked.Count);
    }

    [TestMethod]
    public async Task BookedDate_FinishedPartiesAreLookedUpOnce_AMonthARun_AfterTheNewOnes()
    {
        DateOnly today = DateOnly.FromDateTime(_clock.Now.UtcDateTime);
        await using (ApplicationDbContext ctx = new(_options))
        {
            foreach (int daysAgo in new[] { 30, 40, 100, 500 })
            {
                DateTime start = _clock.Now.UtcDateTime.AddDays(-daysAgo);
                ctx.PartyBookings.Add(new PartyBooking { Id = Guid.NewGuid(), CompanyId = _company.Id, LocationId = _location.Id, StartUtc = start, EndUtc = start.AddHours(2), ExternalSource = BookingImportService.Source, ExternalRef = $"{daysAgo}" });
            }

            await ctx.SaveChangesAsync();
        }

        _booked["9001"] = _booked["40"] = _booked["100"] = new DateTime(2026, 11, 5, 10, 0, 0);
        await ImportAsync(Booking("9001", inDays: 40));
        await ImportAsync(Booking("9001", inDays: 40));
        await ImportAsync(Booking("9001", inDays: 40));

        CollectionAssert.AreEqual(new[]
        {
            (today.AddDays(40), today.AddDays(40)),
            (today.AddDays(-30).AddMonths(-1), today.AddDays(-30)),
            (today.AddDays(-100).AddMonths(-1), today.AddDays(-100))
        }, _bookedAsked);
        await using ApplicationDbContext after = new(_options);
        CollectionAssert.AreEquivalent(new[] { "9001", "40", "100" }, await after.PartyBookings.Where(x => x.ExternalBookedAtUtc != null).Select(x => x.ExternalRef).ToListAsync());
    }

    [TestMethod]
    public async Task BookedDate_TheNewPartiesCantBeRead_FinishedOnesStillAre()
    {
        DateTime start = _clock.Now.UtcDateTime.AddDays(-30);
        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.PartyBookings.Add(new PartyBooking { Id = Guid.NewGuid(), CompanyId = _company.Id, LocationId = _location.Id, StartUtc = start, EndUtc = start.AddHours(2), ExternalSource = BookingImportService.Source, ExternalRef = "30" });
            await ctx.SaveChangesAsync();
        }

        DateOnly today = DateOnly.FromDateTime(_clock.Now.UtcDateTime);
        _bookedFailsFrom = today;
        _booked["30"] = _booked["9001"] = new DateTime(2026, 11, 5, 10, 0, 0);

        BookingImportRunView run = await ImportAsync(Booking("9001", inDays: 40));

        Assert.AreEqual(BookingImportRunStatus.Success, run.Status);
        await using ApplicationDbContext after = new(_options);
        Assert.AreEqual("30", (await after.PartyBookings.SingleAsync(x => x.ExternalBookedAtUtc != null)).ExternalRef);
    }

    [TestMethod]
    public async Task Hires_GetTheKindTheirTypeCountsAs_AndNoChildOrRoom()
    {
        await ImportAsync(Booking(type: Hire));
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);

        // Spelt with other capitals and spaces, it's still the same type.
        BookingImportRunView run = await ImportAsync(Booking(type: $" {Hire.ToUpperInvariant()} "));

        PartyBooking party = await PartyAsync();
        Assert.AreEqual(PrivateHireKind.PlayOnly, party.HireKind);
        Assert.AreEqual(string.Empty, party.ChildName);
        Assert.IsNull(party.ChildAgeTurning);
        Assert.IsNull(party.Room);
        Assert.AreEqual(1, run.Updated);
        Assert.AreEqual(BookingImportRunStatus.NoChanges, (await ImportAsync(Booking(type: $" {Hire.ToUpperInvariant()} "))).Status);
    }

    [TestMethod]
    public async Task Hires_ATypeNobodyHasSet_StaysAParty()
    {
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);
        await ImportAsync(Booking(type: "Play and Laser Party"));

        PartyBooking party = await PartyAsync();
        Assert.IsNull(party.HireKind);
        Assert.AreEqual("Robin", party.ChildName);
    }

    [TestMethod]
    public async Task Hires_WhatAPersonChose_StaysUntilTheTypeCountsAsSomethingElse()
    {
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);
        await ImportAsync(Booking(type: Hire));
        await ChangeAsync(x => x.HireKind = PrivateHireKind.LaserTagOnly);

        await ImportAsync(Booking(type: Hire));
        Assert.AreEqual(PrivateHireKind.LaserTagOnly, (await PartyAsync()).HireKind);

        await ChooseAsync(hires: true, hireAs: PrivateHireKind.LaserTagAndPlay);
        await ImportAsync(Booking(type: Hire));
        Assert.AreEqual(PrivateHireKind.LaserTagAndPlay, (await PartyAsync()).HireKind);

        await ChooseAsync(hires: true, hireAs: null);
        await ImportAsync(Booking(type: Hire));
        PartyBooking party = await PartyAsync();
        Assert.IsNull(party.HireKind);
        Assert.AreEqual("Robin", party.ChildName, "A party again, so it has its child back.");
    }

    [TestMethod]
    public async Task Hires_MarkedByHandBeforeTheSwitch_AreLeftAlone()
    {
        await ImportAsync(Booking(type: Hire));
        await ChangeAsync(x => x.HireKind = PrivateHireKind.LaserTagOnly);
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);

        await ImportAsync(Booking(type: Hire));

        Assert.AreEqual(PrivateHireKind.LaserTagOnly, (await PartyAsync()).HireKind);
    }

    [TestMethod]
    public async Task Food_SetsTheMenu_AndAPersonsChangeStays()
    {
        await ChooseAsync(food: true);
        await ImportAsync(Booking(food: ImportedPartyFood.Cold));
        Assert.AreEqual(PartyMenuType.Cold, (await PartyAsync()).MenuType);

        await ChangeAsync(x => x.MenuType = PartyMenuType.Hot);
        await ImportAsync(Booking(food: ImportedPartyFood.Cold));
        Assert.AreEqual(PartyMenuType.Hot, (await PartyAsync()).MenuType);

        await ChangeAsync(x => x.MenuType = PartyMenuType.Cold);
        await ImportAsync(Booking(food: ImportedPartyFood.Both));
        PartyBooking party = await PartyAsync();
        Assert.AreEqual(PartyMenuType.Cold, party.MenuType, "Both leaves the menu for staff to choose.");
        Assert.AreEqual(ImportedPartyFood.Both, party.ExternalFood);

        await ImportAsync(Booking(food: ImportedPartyFood.Hot));
        Assert.AreEqual(PartyMenuType.Hot, (await PartyAsync()).MenuType);
    }

    [TestMethod]
    public async Task Food_TakenOffThenOrderedAgain_SetsTheMenu()
    {
        await ChooseAsync(food: true);
        await ImportAsync(Booking(food: ImportedPartyFood.Cold));
        await ImportAsync(Booking());
        await ImportAsync(Booking(food: ImportedPartyFood.Hot));

        Assert.AreEqual(PartyMenuType.Hot, (await PartyAsync()).MenuType, "The cold menu came from the import, not from a person.");
    }

    [TestMethod]
    public async Task Hires_LoseTheTimesOnlyPartiesHave_ButKeepAllergiesSomeoneTyped()
    {
        await ImportAsync(Booking(type: Hire));
        await ChangeAsync(x => (x.EatTimeUtc, x.LaserTagTimeUtc, x.AllergyNotes) = (x.StartUtc, x.StartUtc, "Nuts"));
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);
        await ImportAsync(Booking(type: Hire));

        PartyBooking party = await PartyAsync();
        Assert.IsNull(party.EatTimeUtc);
        Assert.IsNull(party.LaserTagTimeUtc);
        Assert.AreEqual("Nuts", party.AllergyNotes);

        party.ContactPhone = "07700900002";
        Result<PartyBooking> saved = await new PartyBookingService(SchedulingTestHelpers.GetFactory(_options)).SaveBookingAsync(SchedulingTestHelpers.AdminScope, party, User);

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.AreEqual("Nuts", (await PartyAsync()).AllergyNotes, "Editing something else kept them.");
    }

    [TestMethod]
    public async Task Hires_EditedByHand_KeepTheirPartyType()
    {
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);
        await ImportAsync(Booking(type: Hire));
        PartyBooking party = await PartyAsync();
        party.ContactPhone = "07700900002";

        Result<PartyBooking> saved = await new PartyBookingService(SchedulingTestHelpers.GetFactory(_options)).SaveBookingAsync(SchedulingTestHelpers.AdminScope, party, User);

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.AreEqual(Hire, (await PartyAsync()).PartyType, "Room rules match on it.");
    }

    [TestMethod]
    public async Task Food_ColdChosenBeforeTheSwitch_IsLeftAlone()
    {
        await ImportAsync(Booking());
        await ChangeAsync(x => x.MenuType = PartyMenuType.Cold);
        await ChooseAsync(food: true);

        await ImportAsync(Booking(food: ImportedPartyFood.Hot));

        Assert.AreEqual(PartyMenuType.Cold, (await PartyAsync()).MenuType);
    }

    [TestMethod]
    public async Task Email_OnlyFillsABlank()
    {
        await ChooseAsync(email: true);
        await ImportAsync(Booking(email: "alex@example.com"));
        Assert.AreEqual("alex@example.com", (await PartyAsync()).ContactEmail);
        _client.Verify(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), true, It.IsAny<CancellationToken>()), Times.Once);

        await ChangeAsync(x => x.ContactEmail = "typed-here@example.com");
        await ImportAsync(Booking(email: "alex@example.com"));
        Assert.AreEqual("typed-here@example.com", (await PartyAsync()).ContactEmail);
    }

    [TestMethod]
    public async Task Choices_ListUpcomingTypesOnce_AndNeedAccessToTheLocation()
    {
        await ImportAsync(Booking("1", type: "Play Party"), Booking("2", type: "play party "), Booking("3", inDays: -2, type: "Old Party"), Booking("4", type: Hire));
        await ChooseAsync(hires: true, hireAs: PrivateHireKind.PlayOnly);

        BookingImportChoicesView view = (await _service.GetChoicesAsync(SchedulingTestHelpers.AdminScope, _location.Id)).Data!;

        Assert.AreEqual(2, view.Types.Count);
        Assert.AreEqual(2, view.Types[0].Upcoming);
        Assert.AreEqual(new BookingImportTypeView(Hire, PrivateHireKind.PlayOnly, 1), view.Types[1]);

        LocationScope elsewhere = ManagerAt(_location.Id + 1);
        Assert.IsFalse((await _service.GetChoicesAsync(elsewhere, _location.Id)).IsSuccess);
        Assert.IsFalse((await _service.SaveChoicesAsync(elsewhere, new BookingImportChoicesInput(_location.Id, true, true, true, true, true, []), User)).IsSuccess);
    }

    [TestMethod]
    public async Task Request_IsUnreadUntilSomeoneReadsIt_AndAgainWhenItChanges()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));
        Guid id = (await PartyAsync()).Id;
        LocationScope manager = ManagerAt(_location.Id);
        Assert.AreEqual(new PartyRequestView(Typed, null), (await Requests().GetAsync(manager, id)).Data);

        Assert.IsTrue((await Requests().MarkReadAsync(manager, id, Typed, User)).IsSuccess);
        Assert.AreEqual(BookingImportRunStatus.NoChanges, (await ImportAsync(Booking(request: Typed))).Status);
        Assert.AreEqual(User, (await RequestAsync())!.ReadByUserId);

        Assert.AreEqual(1, (await ImportAsync(Booking(request: "Now a nut and egg allergy"))).Updated);
        Assert.IsNull((await RequestAsync())!.ReadUtc);
        Assert.IsFalse((await Requests().MarkReadAsync(manager, id, Typed, User)).IsSuccess, "Nobody has read the new text.");

        await ImportAsync(Booking());
        Assert.IsNull((await RequestAsync())!.Text, "Taken off in Just Step.");
    }

    [TestMethod]
    public async Task Request_IsOnlyForManagersAtTheLocation()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));
        Guid id = (await PartyAsync()).Id;
        LocationScope elsewhere = ManagerAt(_location.Id + 1);

        Result<PartyRequestView?> read = await Requests().GetAsync(elsewhere, id);

        Assert.IsFalse(read.IsSuccess);
        Assert.IsNull(read.Data);
        Assert.IsFalse((await Requests().MarkReadAsync(elsewhere, id, Typed, User)).IsSuccess);
    }

    [TestMethod]
    public async Task Request_IsNeverCopiedToTheAllergiesOrNotes()
    {
        await ChooseAsync(hires: true, food: true, requests: true, email: true);
        await ImportAsync(Booking(request: Typed));

        PartyBooking party = await PartyAsync();
        Assert.IsNull(party.AllergyNotes);
        Assert.IsNull(party.Notes);
        Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(party).Contains("Peanut"), "Loading a party must not load its request.");
    }

    [TestMethod]
    public async Task Request_IsNeverInTheLogTheAlertsOrTheRun()
    {
        await ChooseAsync(requests: true);
        BookingImportRunView run = await ImportAsync(Booking(request: Typed));
        await ImportAsync(Booking("9999"));

        Assert.IsFalse($"{run}{string.Join('\n', _log)}{Booking(request: Typed)}".Contains("Peanut"));
        Assert.IsFalse(Booking().ToString().Contains("Carter"), "Nor is anyone's name.");
        Assert.IsFalse(_alerts.Invocations.SelectMany(x => x.Arguments).Any(x => x?.ToString()?.Contains("Peanut") == true));
    }

    [TestMethod]
    public async Task Request_GoesWhenThePartyIsCancelled_AndAnImportDoesNotBringItBack()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));
        PartyBookingService parties = new(SchedulingTestHelpers.GetFactory(_options));
        Guid id = (await PartyAsync()).Id;

        Assert.IsTrue((await parties.SetCancelledAsync(SchedulingTestHelpers.AdminScope, id, true, User)).IsSuccess);
        Assert.IsNull((await RequestAsync())!.Text);

        await ImportAsync(Booking(request: Typed));
        Assert.IsNull((await RequestAsync())!.Text);

        await parties.SetCancelledAsync(SchedulingTestHelpers.AdminScope, id, false, User);
        await ImportAsync(Booking(request: Typed));
        Assert.AreEqual(Typed, (await RequestAsync())!.Text, "Booked again, so staff need it again.");
        Assert.IsNull((await RequestAsync())!.ReadUtc);
    }

    [TestMethod]
    public async Task Request_GoesWhenJustStepCancelsTheParty()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));

        await ImportAsync(Booking("9999"));

        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(PartyBookingStatus.Cancelled, (await ctx.PartyBookings.SingleAsync(x => x.ExternalRef == "8388")).Status);
        Assert.IsNull((await RequestAsync())!.Text);
    }

    [TestMethod]
    [DataRow(29, true)]
    [DataRow(31, false)]
    public async Task Request_OfAPartyOver30DaysOld_IsNotBroughtBack(int daysLater, bool isKept)
    {
        await ChooseAsync(requests: true);
        ExternalBookingDto booking = Booking(inDays: 0, request: Typed);
        _clock.Now = _clock.Now.AddDays(daysLater);

        await ImportAsync(booking);

        Assert.AreEqual(isKept ? Typed : null, (await RequestAsync())?.Text);
    }

    [TestMethod]
    public async Task Request_SwitchedOff_DeletesTheOnesAtThatLocation()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));

        await ChooseAsync(requests: false);
        await ImportAsync(Booking(request: Typed));

        Assert.IsNull((await RequestAsync())!.Text);
    }

    [TestMethod]
    public async Task Request_SwitchedOffWhileJustStepIsAnswering_IsNotBroughtBack()
    {
        await ChooseAsync(requests: true);
        await ImportAsync(Booking(request: Typed));
        _client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await ChooseAsync(requests: false);
                return Result<IReadOnlyList<ExternalBookingDto>>.Ok([Booking(request: Typed)]);
            });

        await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);

        Assert.IsNull((await RequestAsync())!.Text);
    }

    [TestMethod]
    public async Task Request_LeftOverAfterSwitchingOff_IsDeletedByTheNextRun()
    {
        await ImportAsync(Booking());
        Guid party = (await PartyAsync()).Id;

        await using (ApplicationDbContext ctx = new(_options))
        {
            PartyBookingRequest leftOver = new() { PartyBookingId = party, CompanyId = _company.Id };
            leftOver.SetText(Typed);
            ctx.PartyBookingRequests.Add(leftOver);
            await ctx.SaveChangesAsync();
        }

        await ImportAsync(Booking());

        Assert.IsNull((await RequestAsync())!.Text);
    }

    // Kiosks, printouts, the parent's page, notifications and agents must never have the text, so the only
    // code that may name it is the import, the clean-ups and the party's own page.
    [TestMethod]
    public void Request_IsOnlyReachableFromThePartyPageTheImportAndTheCleanUps()
    {
        string src = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", ".."));
        string[] allowed =
        [
            "ApplicationDbContext.cs", "PartyModels.cs", "ExternalBookingDto.cs", "JustStepReportParser.cs", "BookingImportService.cs", "DemoDataWiper.cs",
            "AllergyRetentionHostedService.cs", "PartyBookingService.cs", "IPartyRequestService.cs", "PartyRequestService.cs", "Program.cs", "PartyPage.razor", "PartyTools.cs",
            "ClassicPartyEditor.razor", "GdprService.cs"
        ];
        string[] files = [.. new[] { "Lanyard.Server", "Lanyard.Infrastructure", "Lanyard.Client", "Lanyard.Shared" }
            .SelectMany(x => Directory.EnumerateFiles(Path.Combine(src, x), "*.*", SearchOption.AllDirectories))
            .Where(x => Regex.IsMatch(x, @"\.(cs|razor)$") && !Regex.IsMatch(x, @"[\\/](obj|bin|Migrations)[\\/]"))
            .Where(x => Regex.IsMatch(File.ReadAllText(x), "PartyBookingRequest|PartyRequestService|PartyRequestView"))
            .Select(x => Path.GetFileName(x))];

        CollectionAssert.AreEquivalent(Array.Empty<string>(), files.Except(allowed).ToArray(), "Something new can reach the requests customers typed.");
        Assert.IsFalse(File.ReadAllText(Path.Combine(src, "Lanyard.Server", "LanyardServices", "Services", "Gdpr", "GdprService.cs")).Contains("request.Text"), "Erasing someone only takes their name off.");
        CollectionAssert.Contains(files, "PartyPage.razor");
        Assert.IsFalse(File.ReadAllText(Path.Combine(src, "Lanyard.Server", "LanyardMcp", "Tools", "PartyTools.cs")).Contains("request.Text"), "An agent may only be told there is one.");
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    [TestMethod]
    public async Task ManyPartiesMissingAtOnce_CancelsNone_AndRaisesAnAlert()
    {
        ExternalBookingDto[] all = [.. Enumerable.Range(1, 12).Select(x => Booking($"{x}"))];
        await ImportAsync(all);

        BookingImportRunView run = await ImportAsync(all[..7]);

        Assert.AreEqual(BookingImportRunStatus.PartialSuccess, run.Status);
        StringAssert.Contains(run.Error, "5 of 12");
        _alerts.Verify(a => a.RaiseAsync(It.Is<OperationsAlertRaise>(x => x.Type == OperationsAlertType.PartyBookingImportFailed), It.IsAny<CancellationToken>()), Times.Once);
        await using ApplicationDbContext ctx = new(_options);
        Assert.AreEqual(12, await ctx.PartyBookings.CountAsync(x => x.Status == PartyBookingStatus.Booked));
    }

    [TestMethod]
    [DataRow(12, 4)]
    [DataRow(20, 5)]
    public async Task AFewPartiesMissing_AreCancelled(int booked, int missing)
    {
        ExternalBookingDto[] all = [.. Enumerable.Range(1, booked).Select(x => Booking($"{x}"))];
        await ImportAsync(all);

        BookingImportRunView run = await ImportAsync(all[missing..]);

        Assert.AreEqual(missing, run.Updated);
        Assert.IsNull(run.Error);
    }
}
