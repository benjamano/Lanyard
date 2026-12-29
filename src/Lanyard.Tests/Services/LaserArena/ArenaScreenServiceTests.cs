using System.Text.Json;
using Lanyard.Application.Services;
using Lanyard.Application.Services.LaserArena;
using Lanyard.Application.Services.LaserGames;
using Lanyard.Application.Services.Locations;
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

namespace Lanyard.Tests.Services.LaserArena;

[TestClass]
public class ArenaScreenServiceTests
{
    // Saturday 14 March 2026, before the clocks change, so venue-local time equals UTC.
    private static readonly DateTime Now = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const int CompanyId = 1;

    private readonly Guid _clientId = Guid.NewGuid();
    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly Mock<IGameResultService> _results = new();
    private readonly Mock<ICompanyLocationService> _company = new();
    private readonly Mock<ILocationOpeningHoursService> _hours = new();
    private readonly Mock<IWhatsOnService> _whatsOn = new();
    private readonly LaserGameStatusStore _store = new();
    private readonly Mock<ILaserGameShareService> _share = new();
    private readonly List<Location> _locations = [new Location { Id = 7, Name = "Ipswich", CompanyId = CompanyId, IsActive = true }];

    [TestInitialize]
    public void SetUp()
    {
        SetHallOfFame();
        _results.Setup(x => x.GetRecentGamesAsync(_clientId, 1, CompanyId)).ReturnsAsync(Result<IReadOnlyList<RecentGameDTO>>.Ok([]));
        _company.Setup(x => x.GetCompanyBrandingAsync(CompanyId)).ReturnsAsync(Result<CompanyBrandingInfo>.Ok(new CompanyBrandingInfo(CompanyId, "Play2Day", "#C32C28", null, null)));
        _company.Setup(x => x.GetLocationsAsync(CompanyId)).ReturnsAsync(() => Result<List<Location>>.Ok(_locations));
        SetOpening(new OpeningCalendar(SaturdayHours, []));
        _whatsOn.Setup(x => x.GetDashboardDayAsync(null, CompanyId, 7, It.IsAny<DateOnly>())).ReturnsAsync((LocationScope? _, int _, int _, DateOnly day) => Result<WhatsOnDay>.Ok(new WhatsOnDay(day, [], [], WhatsOnTotals.Empty)));
    }

    private static LocationOpeningHours[] SaturdayHours =>
    [
        new() { LocationId = 7, DayOfWeek = DayOfWeek.Saturday, OpensAt = new TimeOnly(9, 0), ClosesAt = new TimeOnly(12, 0), IsActive = true },
        new() { LocationId = 7, DayOfWeek = DayOfWeek.Saturday, OpensAt = new TimeOnly(13, 30), ClosesAt = new TimeOnly(18, 0), IsActive = true }
    ];

    private void SetOpening(OpeningCalendar opening) =>
        _hours.Setup(x => x.GetCalendarAsync(It.IsAny<int>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>())).ReturnsAsync(Result<OpeningCalendar>.Ok(opening));

    private void SetHallOfFame(params HallOfFameEntryDTO[] entries)
    {
        _results.Setup(x => x.GetTopScoresAsync(It.IsAny<HallOfFamePeriod>(), 8, _clientId, CompanyId)).ReturnsAsync(Result<IReadOnlyList<HallOfFameEntryDTO>>.Ok(entries));
        _results.Setup(x => x.GetTopAccuracyAsync(It.IsAny<HallOfFamePeriod>(), 8, _clientId, CompanyId)).ReturnsAsync(Result<IReadOnlyList<HallOfFameEntryDTO>>.Ok(entries));
    }

    private void SetParties(params PartyBooking[] parties) =>
        _whatsOn.Setup(x => x.GetDashboardDayAsync(null, CompanyId, 7, new DateOnly(2026, 3, 14))).ReturnsAsync(Result<WhatsOnDay>.Ok(
            PublicWhatsOn.For(new WhatsOnDay(new DateOnly(2026, 3, 14), [.. parties.Select(PartyWhatsOnSource.ToItem)], [], WhatsOnTotals.Empty))));

    private async Task<ArenaIdleData> LoadAsync(DateTime? now = null, bool showParties = true)
    {
        ArenaScreenService service = new(SchedulingTestHelpers.GetFactory(_options), _results.Object, _company.Object, _hours.Object, _whatsOn.Object, _store, _share.Object, NullLogger<ArenaScreenService>.Instance);
        Result<ArenaIdleData> result = await service.GetIdleDataAsync(CompanyId, _clientId, HallOfFamePeriod.ThisWeek, showParties, "https://lanyard.test/", now ?? Now);

        Assert.IsTrue(result.IsSuccess, result.Error);
        return result.Data!;
    }

    private static PartyBooking Party(int hour) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = CompanyId,
        LocationId = 7,
        ChildName = "Ava",
        ChildAgeTurning = 7,
        ContactName = "Sam Jones",
        PartyType = "Play + Laser",
        Room = "Party room 1",
        StartUtc = Now.Date.AddHours(hour),
        EndUtc = Now.Date.AddHours(hour + 2)
    };

    [TestMethod]
    public async Task TheLatestGame_IsTheOneTheKioskJustHadSaved_AndOnlyOnItsOwnDay()
    {
        Guid game = Guid.NewGuid();
        _share.Setup(x => x.GetLinkAsync(game, CompanyId)).ReturnsAsync(Result<SharedGameLink?>.Ok(new SharedGameLink("abc", Now.AddMinutes(-20), false, Now.AddMinutes(-5))));

        Assert.IsNull((await LoadAsync()).LatestGame, "Nothing saved since the server started.");

        _store.SetLastSavedGame(_clientId, new SavedLaserGame(game, []));
        ArenaSharedGame shared = (await LoadAsync()).LatestGame!;
        Assert.AreEqual("11:40", shared.StartedAt);
        StringAssert.StartsWith(shared.CodeImage, "data:image/png;base64,");
        Assert.IsNull((await LoadAsync(Now.AddDays(1))).LatestGame, "Yesterday's last game.");

        _share.Setup(x => x.GetLinkAsync(game, CompanyId)).ReturnsAsync(Result<SharedGameLink?>.Fail("The database is away."));
        Assert.IsTrue((await LoadAsync()).LatestGameFailed, "Not the same as a game with no code.");

        _store.SetLastSavedGame(_clientId, null);
        Assert.IsNull((await LoadAsync()).LatestGame, "Another game has started.");
    }

    // The screen faces the public. Nothing about whose party it is may get as far as the browser.
    [TestMethod]
    public async Task Parties_NeverCarryAChildsOrHirersName()
    {
        PartyBooking hire = Party(16);
        hire.HireKind = PrivateHireKind.LaserTagOnly;
        SetParties(Party(15), hire);

        ArenaIdleData data = await LoadAsync();
        string sent = JsonSerializer.Serialize(data);

        Assert.AreEqual(new ArenaNextItem("15:00", "Play + Laser", "Party room 1"), data.Upcoming[0].Item);
        Assert.AreEqual(PrivateHireKind.LaserTagOnly.Label(), data.Upcoming[1].Item.What);
        Assert.DoesNotContain("Ava", sent);
        Assert.DoesNotContain("turning", sent);
        Assert.DoesNotContain("Sam", sent);
    }

    [TestMethod]
    public async Task Parties_LeaveOutTheStartedCancelledAndProvisional()
    {
        PartyBooking cancelled = Party(14), provisional = Party(15);
        cancelled.Status = PartyBookingStatus.Cancelled;
        provisional.ExternalIsProvisional = true;
        SetParties(Party(11), cancelled, provisional, Party(17));

        Assert.AreEqual("17:00", (await LoadAsync()).Upcoming.Single().Item.Time);
        Assert.IsEmpty((await LoadAsync(showParties: false)).Upcoming);
    }

    [TestMethod]
    public async Task OpeningHours_CoverSplitDays_ClosedDays_AndUnsetWeeks()
    {
        Assert.AreEqual("Open today 09:00 to 12:00 and 13:30 to 18:00", (await LoadAsync()).OpeningHours);
        Assert.AreEqual("Closed today", (await LoadAsync(Now.AddDays(1))).OpeningHours);

        SetOpening(new OpeningCalendar([], []));
        Assert.IsNull((await LoadAsync()).OpeningHours);

        DateOnly today = RotaTime.LocalDate(Now);
        SetOpening(new OpeningCalendar(SaturdayHours,
            [new RotaHoliday { CompanyId = CompanyId, LocationId = 7, Name = "Refit", Kind = RotaHolidayKind.Closed, StartDate = today, EndDate = today }]));
        Assert.AreEqual("Closed today", (await LoadAsync()).OpeningHours, "The name is for staff.");
    }

    [TestMethod]
    public async Task AKioskWithNoLocation_InACompanyWithSeveral_ShowsNoVenueDetails()
    {
        _locations.Add(new Location { Id = 8, Name = "Norwich", CompanyId = CompanyId, IsActive = true });
        SetParties(Party(15));

        ArenaIdleData data = await LoadAsync();
        Assert.IsNull(data.OpeningHours);
        Assert.IsEmpty(data.Upcoming);

        await using (ApplicationDbContext ctx = new(_options))
        {
            ctx.Clients.Add(new Client { Id = _clientId, CompanyId = CompanyId, Name = "Arena", LocationId = 7 });
            await ctx.SaveChangesAsync();
        }

        Assert.HasCount(1, (await LoadAsync()).Upcoming);
    }

    [TestMethod]
    public async Task Records_UseTheGunsName_AndSayWhenTheyWereSet()
    {
        SetHallOfFame(
            new HallOfFameEntryDTO { GunId = 4, PlayerName = "Viper", Score = 900, Accuracy = 60, PlayedAtUtc = Now.AddHours(-1) },
            new HallOfFameEntryDTO { GunId = 7, Score = 800, Accuracy = 50, PlayedAtUtc = Now.AddDays(-2) },
            new HallOfFameEntryDTO { GunId = 9, Score = 700, Accuracy = 40, PlayedAtUtc = Now.AddDays(-40) });

        ArenaIdleData data = await LoadAsync();

        Assert.AreEqual("Viper", data.TopScores[0].Label);
        Assert.AreEqual("today 11:00", data.TopScores[0].WhenShort);
        Assert.AreEqual("Gun 7", data.TopScores[1].Label);
        CollectionAssert.AreEqual(new[] { "Thursday", "12:00" }, data.TopScores[1].When.ToArray());
        Assert.AreEqual("2 Feb 2026", data.TopScores[2].WhenShort);
        Assert.AreEqual(60, data.BestAccuracy[0].Value);
        Assert.AreEqual("this week", data.Period);
    }

    [TestMethod]
    public async Task PlayedToday_LooksAtTheVenuesDay()
    {
        Assert.IsFalse((await LoadAsync()).PlayedToday);

        _results.Setup(x => x.GetRecentGamesAsync(_clientId, 1, CompanyId)).ReturnsAsync(Result<IReadOnlyList<RecentGameDTO>>.Ok([new RecentGameDTO { EndedAtUtc = Now.AddHours(-2) }]));
        Assert.IsTrue((await LoadAsync()).PlayedToday);
        Assert.IsFalse((await LoadAsync(Now.AddDays(1))).PlayedToday);
    }
}
