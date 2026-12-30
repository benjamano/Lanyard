using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Lanyard.Tests.TestUtilities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Services.BookingImport;

// Keeping booked sessions the same as Just Step Online, beside the parties but apart from them.
// One at a time: past sessions are held to one run per location, and every test's location has the same id.
[TestClass]
[DoNotParallelize]
public class BookedSessionImportTests
{
    private const string Play = "Open play";
    private static readonly DateOnly Today = new(2027, 3, 1);

    private DbContextOptions<ApplicationDbContext> _options = null!;
    private Company _company = null!;
    private Location _location = null!;
    private BookingImportService _service = null!;
    private readonly Mock<IJustStepClient> _client = new();
    private readonly Mock<IOperationsAlertWriter> _alerts = new();
    private readonly List<(DateOnly From, DateOnly To, IReadOnlyCollection<DateOnly> Days)> _asked = [];

    // Never makes a test wait.
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => System.CreateTimer(callback, state, TimeSpan.Zero, period);
    }

    private sealed class Protector : IDataProtector, IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }

    [TestInitialize]
    public async Task SetUpAsync()
    {
        _options = SchedulingTestHelpers.GetInMemoryOptions();
        (_company, _location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(_options);
        _alerts.Setup(a => a.RaiseAsync(It.IsAny<OperationsAlertRaise>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result<OperationsAlertRaiseOutcome>.Ok(OperationsAlertRaiseOutcome.Created));
        _alerts.Setup(a => a.ResolveAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result<bool>.Ok(true));
        _service = new(factory, factory, _client.Object, _alerts.Object, new Protector(), new Clock(), NullLogger<BookingImportService>.Instance);
        Parties(Result<IReadOnlyList<ExternalBookingDto>>.Ok([]));

        Result<BookingImportSettingsView> saved = await _service.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(_location.Id, true, "venue@example.com", "secret-password", 1, 7, 23), "admin");
        Assert.IsTrue(saved.IsSuccess, saved.Error);
        await SwitchAsync(true);
    }

    private async Task SwitchAsync(bool on)
    {
        Result<BookingImportChoicesView> saved = await _service.SaveChoicesAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportChoicesInput(_location.Id, false, false, false, false, on, []), "admin");
        Assert.IsTrue(saved.IsSuccess, saved.Error);
    }

    private async Task<List<int>> SessionLocationsAsync(LocationScope? scope = null)
    {
        Result<List<int>> result = await _service.GetSessionLocationIdsAsync(scope ?? SchedulingTestHelpers.AdminScope);
        Assert.IsTrue(result.IsSuccess, result.Error);
        return result.Data!;
    }

    [TestMethod]
    public async Task SessionLocations_NeedBothTheImportAndSessionsSwitchedOn()
    {
        CollectionAssert.AreEqual(new[] { _location.Id }, await SessionLocationsAsync());

        await SwitchAsync(false);
        Assert.IsEmpty(await SessionLocationsAsync());

        await SwitchAsync(true);
        await _service.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(_location.Id, false, "venue@example.com", null, 1, 7, 23), "admin");
        Assert.IsEmpty(await SessionLocationsAsync());
    }

    [TestMethod]
    public async Task SessionLocations_LeaveOutOnesAManagerDoesNotRun()
    {
        CollectionAssert.AreEqual(new[] { _location.Id }, await SessionLocationsAsync(SchedulingTestHelpers.ManagerScopeFor(_location)));

        Location other = new() { Id = _location.Id + 1, Name = "Harbourside", CompanyId = _company.Id };
        Assert.IsEmpty(await SessionLocationsAsync(SchedulingTestHelpers.ManagerScopeFor(other)));
    }

    // The settings of a closed location, or one that stopped using Parties, stay as they were.
    [TestMethod]
    public async Task SessionLocations_LeaveOutClosedOnes_AndOnesWithoutParties()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            await TestFeatures.SwitchOffForCompanyAsync(ctx, _company.Id, CompanyFeature.Parties);
            await ctx.SaveChangesAsync();
        }

        Assert.IsEmpty(await SessionLocationsAsync());

        await using (ApplicationDbContext ctx = new(_options))
        {
            await TestFeatures.SwitchOnEverywhereAsync(ctx);
            Assert.HasCount(1, await SessionLocationsAsync());

            (await ctx.Locations.SingleAsync(x => x.Id == _location.Id)).IsActive = false;
            await ctx.SaveChangesAsync();
        }

        Assert.IsEmpty(await SessionLocationsAsync());
    }

    private void Parties(Result<IReadOnlyList<ExternalBookingDto>> answer, bool signsIn = true) =>
        _client.Setup(c => c.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((JustStepVisit visit, DateOnly _, DateOnly _, bool _, CancellationToken _) => visit.SignedIn = signsIn)
            .ReturnsAsync(answer);

    private static ExternalSessionDto Session(int inDays = 5, string name = Play, int bookings = 3, int children = 6, int? adults = 4, int? places = null, decimal? takings = 30) =>
        new(name, Today.AddDays(inDays), new TimeOnly(10, 0), new TimeOnly(13, 30), bookings, children, adults, places, takings);

    private void Sessions(Result<ExternalSessionsDto> answer) =>
        _client.Setup(c => c.FetchSessionsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<IReadOnlyCollection<DateOnly>>(), It.IsAny<CancellationToken>()))
            .Callback((JustStepVisit _, DateOnly from, DateOnly to, IReadOnlyCollection<DateOnly> days, CancellationToken _) => _asked.Add((from, to, days)))
            .ReturnsAsync(answer);

    private Task<BookingImportRunView> ImportAsync(params ExternalSessionDto[] sessions) => ImportAsync([], sessions);

    private Task<BookingImportRunView> ImportAsync(DateOnly[] placesDays, params ExternalSessionDto[] sessions)
    {
        Sessions(Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto(sessions, placesDays, 0)));
        return _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);
    }

    private async Task<List<BookedSession>> SavedAsync(bool all = false)
    {
        await using ApplicationDbContext ctx = new(_options);
        return await ctx.BookedSessions.AsNoTracking().Where(x => all || x.IsActive).OrderBy(x => x.StartUtc).ToListAsync();
    }

    // Totals are all there's a place for. A new column here needs this test changing, and a think about why.
    [TestMethod]
    public void BookedSession_HasNowhereToPutAPerson()
    {
        CollectionAssert.AreEquivalent(new[] { "ExternalSource", "Name" }, typeof(BookedSession).GetProperties().Where(x => x.PropertyType == typeof(string)).Select(x => x.Name).ToList());
        CollectionAssert.AreEquivalent(new[] { "Name" }, typeof(ExternalSessionDto).GetProperties().Where(x => x.PropertyType == typeof(string)).Select(x => x.Name).ToList());
    }

    [TestMethod]
    public async Task SwitchedOff_NothingIsRead()
    {
        await SwitchAsync(false);
        await ImportAsync(Session());

        Assert.AreEqual(0, _asked.Count);
        Assert.AreEqual(0, (await SavedAsync(all: true)).Count);
    }

    [TestMethod]
    public async Task ImportingAgain_ChangesNothing_ThenOnlyWhatChanged()
    {
        BookingImportRunView first = await ImportAsync(Session());
        BookingImportRunView second = await ImportAsync(Session());
        BookingImportRunView third = await ImportAsync(Session(bookings: 4, children: 8, adults: 5));

        Assert.AreEqual((BookingImportRunStatus.Success, 3, 1), (first.Status, first.SessionsSeen, first.SessionsChanged));
        Assert.AreEqual((BookingImportRunStatus.NoChanges, 0), (second.Status, second.SessionsChanged));
        Assert.AreEqual(1, third.SessionsChanged);
        BookedSession saved = (await SavedAsync(all: true)).Single();
        Assert.AreEqual((4, 8, 5, new DateTime(2027, 3, 6, 10, 0, 0)), (saved.Bookings, saved.Children, saved.Adults, saved.StartUtc));
    }

    [TestMethod]
    public async Task Takings_FollowTheReport_AndAreKeptWhileTheBookingsAreTheSame()
    {
        await ImportAsync(Session(takings: 45.5m));
        await ImportAsync(Session(takings: null));
        Assert.AreEqual(45.5m, (await SavedAsync()).Single().Takings);

        await ImportAsync(Session(bookings: 4, takings: null));
        Assert.IsNull((await SavedAsync()).Single().Takings);

        await ImportAsync(Session(bookings: 4, takings: 60));
        Assert.AreEqual(60, (await SavedAsync()).Single().Takings);

        await ImportAsync(Session(inDays: 6));
        Assert.AreEqual(0, (await SavedAsync(all: true)).First().Takings, "Nobody is booked into it any more.");
    }

    [TestMethod]
    public async Task Places_AreKeptOnceJustStepStopsGivingThem()
    {
        await ImportAsync([Today], Session(inDays: 0, places: 300));
        await ImportAsync(Session(inDays: 0));

        Assert.AreEqual(300, (await SavedAsync()).Single().Places);
    }

    [TestMethod]
    public async Task GoneFromTheReport_IsHidden_ButStaysAsEmptyWhenItWasOnSale()
    {
        await ImportAsync([Today], Session(inDays: 0, places: 300), Session(inDays: 5), Session(inDays: 6));
        await ImportAsync(Session(inDays: 6));

        List<BookedSession> saved = await SavedAsync();
        Assert.AreEqual(2, saved.Count);
        Assert.AreEqual((0, 0, 0, 300), (saved[0].Bookings, saved[0].Children, saved[0].Adults, saved[0].Places));
    }

    [TestMethod]
    public async Task OnSaleButTakenOff_IsHidden()
    {
        DateOnly day = Today.AddDays(5);
        await ImportAsync([day], Session(places: 300, bookings: 0, children: 0, adults: 0), Session(inDays: 6));
        await ImportAsync([day], Session(inDays: 6));

        Assert.AreEqual(1, (await SavedAsync()).Count);
    }

    [TestMethod]
    public async Task EmptyReport_ChangesNothing()
    {
        await ImportAsync(Session());
        BookingImportRunView run = await ImportAsync();

        Assert.AreEqual(3, (await SavedAsync()).Single().Bookings);
        Assert.IsNull(run.SessionsError);
    }

    [TestMethod]
    public async Task ManyMissingAtOnce_KeepsThoseAsTheyWere_CountsTheRest_AndSaysSo()
    {
        await ImportAsync([.. Enumerable.Range(1, 10).Select(x => Session(inDays: x))]);
        BookingImportRunView run = await ImportAsync([.. Enumerable.Range(1, 5).Select(x => Session(inDays: x, bookings: 9))]);

        Assert.AreEqual(10, (await SavedAsync()).Count);
        CollectionAssert.AreEqual(new[] { 9, 9, 9, 9, 9, 3, 3, 3, 3, 3 }, (await SavedAsync()).Select(x => x.Bookings).ToList());
        Assert.AreEqual((BookingImportRunStatus.PartialSuccess, 5), (run.Status, run.SessionsChanged));
        StringAssert.Contains(run.SessionsError, "5 of 10 upcoming sessions");
        _alerts.Verify(a => a.RaiseAsync(It.Is<OperationsAlertRaise>(x => x.DedupKey == $"juststep-sessions:{_location.Id}"), It.IsAny<CancellationToken>()), Times.Once);
    }

    // What the message tells people to do when the sessions really are off.
    [TestMethod]
    public async Task ManyMissingAtOnce_SwitchingOffAndOnAgain_ClearsThem()
    {
        await ImportAsync([.. Enumerable.Range(1, 10).Select(x => Session(inDays: x))]);
        await SwitchAsync(false);
        await SwitchAsync(true);
        BookingImportRunView run = await ImportAsync([.. Enumerable.Range(1, 5).Select(x => Session(inDays: x))]);

        Assert.IsNull(run.SessionsError);
        Assert.AreEqual(5, (await SavedAsync()).Count);
    }

    [TestMethod]
    public async Task FinishedSessionMissing_KeepsItsNumbers_UnlessItWasRenamed()
    {
        await ImportAsync(Session(inDays: -3), Session(inDays: -2), Session());
        BookingImportRunView run = await ImportAsync(Session(inDays: -2, name: "Family play"), Session());

        Assert.IsNull(run.SessionsError);
        CollectionAssert.AreEqual(new[] { (Play, 3), ("Family play", 3), (Play, 3) }, (await SavedAsync()).Select(x => (x.Name, x.Bookings)).ToList());
    }

    [TestMethod]
    public async Task OneBookingWithoutATime_IsNotedOnTheRun_WithoutAnAlert()
    {
        Sessions(Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([Session()], [], 1)));
        BookingImportRunView run = await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);

        Assert.AreEqual((BookingImportRunStatus.PartialSuccess, 1), (run.Status, run.SessionsChanged));
        StringAssert.Contains(run.SessionsError, "1 session booking has no time");
        _alerts.Verify(a => a.RaiseAsync(It.IsAny<OperationsAlertRaise>(), It.IsAny<CancellationToken>()), Times.Never);
        _alerts.Verify(a => a.ResolveAsync(_company.Id, $"juststep-sessions:{_location.Id}", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task ImportSwitchedOff_HidesTheOnesToCome_AndKeepsThePast()
    {
        await ImportAsync(Session(inDays: -3), Session());
        Result<BookingImportSettingsView> saved = await _service.SaveSettingsAsync(SchedulingTestHelpers.AdminScope,
            new BookingImportSettingsInput(_location.Id, false, "venue@example.com", null, 1, 7, 23), "admin");

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.AreEqual(Today.AddDays(-3), DateOnly.FromDateTime((await SavedAsync()).Single().StartUtc));
    }

    // Left behind by a run that was saving them as they were switched off.
    [TestMethod]
    public async Task SwitchedOffWhileSaving_TheNextRunHidesThem()
    {
        await ImportAsync(Session());
        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.BookingImportSettings.SingleAsync()).ImportSessions = false;
            await ctx.SaveChangesAsync();
        }

        await ImportAsync(Session());
        Assert.AreEqual(0, (await SavedAsync()).Count);
    }

    [TestMethod]
    public async Task PartiesFail_AndSessionsAreSwitchedOffMeanwhile_IsAFailure()
    {
        Parties(Result<IReadOnlyList<ExternalBookingDto>>.Fail(JustStepClient.ReportChangedMessage));
        _client.Setup(c => c.FetchSessionsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<IReadOnlyCollection<DateOnly>>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await SwitchAsync(false);
                return Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([Session()], [], 0));
            });

        BookingImportRunView run = await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);

        Assert.AreEqual(BookingImportRunStatus.Failed, run.Status);
        Assert.AreEqual(0, (await SavedAsync()).Count);
    }

    [TestMethod]
    public async Task EventTakenOffTheList_KeepsItsName()
    {
        await ImportAsync(Session());
        await ImportAsync(Session(name: "Other session", bookings: 5));

        BookedSession saved = (await SavedAsync(all: true)).Single();
        Assert.AreEqual((Play, 5), (saved.Name, saved.Bookings));
    }

    // Both at once can't both have the saved name.
    [TestMethod]
    public async Task UnlistedEvent_BesideTheListedOneAtTheSameTime_StaysApart()
    {
        await ImportAsync(Session());
        BookingImportRunView run = await ImportAsync(Session(), Session(name: "Other session", bookings: 5));

        Assert.IsNull(run.SessionsError);
        CollectionAssert.AreEquivalent(new[] { (Play, 3), ("Other session", 5) }, (await SavedAsync()).Select(x => (x.Name, x.Bookings)).ToList());
    }

    [TestMethod]
    public async Task EventRenamedOrMovedInJustStep_ReplacesTheOldOne()
    {
        DateOnly[] days = [.. Enumerable.Range(1, 10).Select(Today.AddDays)];
        await ImportAsync(days, [.. Enumerable.Range(1, 10).Select(x => Session(inDays: x, places: 300))]);
        BookingImportRunView renamed = await ImportAsync([.. Enumerable.Range(1, 10).Select(x => Session(inDays: x, name: "Family play"))]);

        Assert.IsNull(renamed.SessionsError);
        Assert.IsTrue((await SavedAsync()).All(x => x.Name == "Family play"));

        BookingImportRunView moved = await ImportAsync([.. Enumerable.Range(1, 10).Select(x => Session(inDays: x, name: "Family play") with { Start = new TimeOnly(11, 0) })]);

        Assert.IsNull(moved.SessionsError);
        Assert.AreEqual(10, (await SavedAsync()).Count);
        Assert.IsTrue((await SavedAsync()).All(x => x.StartUtc.Hour == 11));
    }

    [TestMethod]
    public async Task NoTimesCouldBeRead_ChangesNothing_AndSaysSo()
    {
        await ImportAsync(Session());
        Sessions(Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([], [], 200)));
        BookingImportRunView run = await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);

        StringAssert.Contains(run.SessionsError, "200 session bookings have no time");
        Assert.AreEqual(3, (await SavedAsync()).Single().Bookings);
    }

    [TestMethod]
    public async Task AdultsNotKnown_KeepsTheLastOnlyWhileTheBookingsAreTheSame()
    {
        await ImportAsync(Session());
        await ImportAsync(Session(adults: null));
        Assert.AreEqual(4, (await SavedAsync()).Single().Adults);

        await ImportAsync(Session(bookings: 4, adults: null));
        Assert.IsNull((await SavedAsync()).Single().Adults);
    }

    [TestMethod]
    public async Task PartiesFail_SessionsStillComeIn()
    {
        Parties(Result<IReadOnlyList<ExternalBookingDto>>.Fail(JustStepClient.ReportChangedMessage));
        BookingImportRunView run = await ImportAsync(Session());

        Assert.AreEqual((BookingImportRunStatus.PartialSuccess, JustStepClient.ReportChangedMessage), (run.Status, run.Error));
        Assert.IsNull(run.SessionsError);
        Assert.AreEqual(1, (await SavedAsync()).Count);
    }

    // Trying again straight away could lock the account.
    [TestMethod]
    public async Task SignInFails_SessionsAreNotTried()
    {
        Parties(Result<IReadOnlyList<ExternalBookingDto>>.Fail(JustStepClient.RejectedSignInMessage), signsIn: false);
        BookingImportRunView run = await ImportAsync(Session());

        Assert.AreEqual(BookingImportRunStatus.LoginFailed, run.Status);
        Assert.AreEqual(0, _asked.Count);
    }

    [TestMethod]
    public async Task SessionsFail_PartiesStillComeIn_AndTheAlertClearsLater()
    {
        Parties(Result<IReadOnlyList<ExternalBookingDto>>.Ok([new ExternalBookingDto("8388", Today.AddDays(9), new TimeOnly(11, 30), new TimeOnly(13, 30), "Play Party",
            "Alex Carter", "07700900001", "Robin", null, 10, 180m, 50m, 130m, false)]));
        Sessions(Result<ExternalSessionsDto>.Fail(JustStepClient.SessionsChangedMessage));
        BookingImportRunView run = await _service.RunImportAsync(_company.Id, _location.Id, BookingImportTrigger.Scheduled);

        Assert.AreEqual((BookingImportRunStatus.PartialSuccess, 1, (string?)null, JustStepClient.SessionsChangedMessage), (run.Status, run.Imported, run.Error, run.SessionsError));

        await ImportAsync(Session());
        _alerts.Verify(a => a.ResolveAsync(_company.Id, $"juststep-sessions:{_location.Id}", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestMethod]
    public async Task PlacesDays_AreTodayAndTomorrow_ThenTheLongestSinceTheyWereRead()
    {
        await ImportAsync([Today.AddDays(3)], [.. Enumerable.Range(3, 15).Select(x => Session(inDays: x, places: 300))]);
        await ImportAsync([.. Enumerable.Range(3, 15).Select(x => Session(inDays: x))]);

        List<DateOnly> days = [.. _asked[^1].Days];
        Assert.AreEqual(12, days.Count);
        CollectionAssert.AreEqual(new[] { Today, Today.AddDays(1), Today.AddDays(4) }, days.Take(3).ToList());
        CollectionAssert.DoesNotContain(days, Today.AddDays(3));
    }

    [TestMethod]
    public async Task SwitchingOff_HidesTheOnesToCome_AndKeepsThePast()
    {
        await ImportAsync(Session(inDays: -3), Session());
        BookingImportChoicesView choices = (await _service.GetChoicesAsync(SchedulingTestHelpers.AdminScope, _location.Id)).Data!;
        Assert.AreEqual((true, 3), (choices.Sessions, choices.UpcomingSessionBookings));

        await SwitchAsync(false);
        Assert.AreEqual(Today.AddDays(-3), DateOnly.FromDateTime((await SavedAsync()).Single().StartUtc));

        await SwitchAsync(true);
        await ImportAsync(Session(inDays: -3), Session());
        Assert.AreEqual(2, (await SavedAsync(all: true)).Count(x => x.IsActive));
    }

    [TestMethod]
    public async Task PastSessions_GoAMonthAtATime_UpToWhereTheImportStarts()
    {
        Sessions(Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([], [], 0)));
        Result<BookingImportRunView> result = await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2026, 12, 10));

        Assert.IsTrue(result.IsSuccess, result.Error);
        CollectionAssert.AreEqual(new[]
        {
            (new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 21)), (new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)), (new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 31))
        }, _asked.Select(x => (x.From, x.To)).ToList());
        Assert.IsTrue(_asked.All(x => x.Days.Count == 0));
        Assert.AreEqual(BookingImportTrigger.PastSessions, result.Data!.Trigger);
    }

    [TestMethod]
    public async Task PastSessions_StopWhenOneMonthFails_AndSayWhy()
    {
        Sessions(Result<ExternalSessionsDto>.Fail("Just Step Online took too long to answer."));
        Result<BookingImportRunView> result = await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2025, 1, 1));

        Assert.AreEqual(1, _asked.Count);
        Assert.AreEqual((BookingImportRunStatus.Failed, "Just Step Online took too long to answer."), (result.Data!.Status, result.Data.SessionsError));
    }

    [TestMethod]
    public async Task PastSessions_OneBookingWithoutATime_IsNotAFailure()
    {
        Sessions(Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([], [], 1)));
        Result<BookingImportRunView> result = await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2026, 12, 10));

        Assert.AreEqual(3, _asked.Count);
        Assert.AreEqual(BookingImportRunStatus.PartialSuccess, result.Data!.Status);
    }

    [TestMethod]
    public async Task PastSessions_SwitchedOffPartway_StopAsking()
    {
        _client.Setup(c => c.FetchSessionsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<IReadOnlyCollection<DateOnly>>(), It.IsAny<CancellationToken>()))
            .Returns(async (JustStepVisit _, DateOnly from, DateOnly to, IReadOnlyCollection<DateOnly> days, CancellationToken _) =>
            {
                _asked.Add((from, to, days));
                await SwitchAsync(false);
                return Result<ExternalSessionsDto>.Ok(new ExternalSessionsDto([], [], 0));
            });

        Result<BookingImportRunView> result = await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2025, 1, 1));

        Assert.AreEqual(1, _asked.Count);
        StringAssert.Contains(result.Data!.SessionsError, "switched off");
    }

    [TestMethod]
    public async Task PastSessions_StoredPasswordUnreadable_DoesNotSignIn()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            (await ctx.BookingImportSettings.SingleAsync()).PasswordProtected = "not base64!";
            await ctx.SaveChangesAsync();
        }

        Result<BookingImportRunView> result = await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2026, 1, 1));

        StringAssert.Contains(result.Error, "password couldn't be read");
        Assert.AreEqual(0, _asked.Count);
    }

    [TestMethod]
    public async Task PastSessions_NeedTheSwitch_AValidDay_AndTheirOwnLocation()
    {
        Assert.IsFalse((await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2020, 12, 31))).IsSuccess);
        Assert.IsFalse((await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, Today)).IsSuccess);
        Assert.IsFalse((await _service.BringInPastSessionsAsync(new(false, _location.Id + 1, _company.Id, "Venue", IsManager: true), _location.Id, new DateOnly(2026, 1, 1))).IsSuccess);

        await SwitchAsync(false);
        Assert.IsFalse((await _service.BringInPastSessionsAsync(SchedulingTestHelpers.AdminScope, _location.Id, new DateOnly(2026, 1, 1))).IsSuccess);
        Assert.AreEqual(0, _asked.Count);
    }
}
