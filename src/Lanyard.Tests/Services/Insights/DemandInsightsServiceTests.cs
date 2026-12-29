using Lanyard.Tests.TestUtilities;
using Lanyard.Application.Services.Insights;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Tenancy;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Insights;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text;

namespace Lanyard.Tests.Services.Insights;

[TestClass]
public class DemandInsightsServiceTests
{
    // Friday 16 October 2026, midday UK time.
    private static readonly DateTime Now = new(2026, 10, 16, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Monday = new(2026, 10, 5);
    private static readonly InsightsQuery Week = new(null, Monday, Monday.AddDays(6));

    private sealed class TestTenant(int? companyId, bool isSystem = false) : ITenantContext
    {
        public bool IsSystem => isSystem;
        public int? CompanyId => isSystem ? null : companyId;
        public bool IsPlatformAdmin => false;
        public int? ManageableCompanyId => isSystem ? null : companyId ?? -1;
        public bool CanManageCompany(int id) => ManageableCompanyId is null || ManageableCompanyId == id;
    }

    private record Fixture(
        DbContextOptions<ApplicationDbContext> Options,
        Company Company,
        Location Ipswich,
        Location Wisbech,
        Company OtherCompany,
        Location OtherLocation,
        Guid IpswichKiosk,
        Guid WisbechKiosk,
        Guid UnassignedKiosk,
        Guid OtherCompanyKiosk);

    private static async Task<Fixture> SeedAsync()
    {
        DbContextOptions<ApplicationDbContext> options = SchedulingTestHelpers.GetInMemoryOptions();
        (Company company, Location ipswich) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Play2Day", "Ipswich");
        (Company otherCompany, Location otherLocation) = await SchedulingTestHelpers.SeedCompanyAsync(options, "Other Co", "Elsewhere");

        Location wisbech;
        Guid ipswichKiosk = Guid.NewGuid(), wisbechKiosk = Guid.NewGuid(), unassignedKiosk = Guid.NewGuid(), otherKiosk = Guid.NewGuid();

        await using (ApplicationDbContext ctx = new(options))
        {
            wisbech = new Location { CompanyId = company.Id, Name = "Wisbech", IsActive = true };
            ctx.Locations.Add(wisbech);
            await ctx.SaveChangesAsync();

            ctx.Clients.AddRange(
                new Client { Id = ipswichKiosk, CompanyId = company.Id, Name = "Ipswich arena", LocationId = ipswich.Id },
                new Client { Id = wisbechKiosk, CompanyId = company.Id, Name = "Wisbech arena", LocationId = wisbech.Id },
                new Client { Id = unassignedKiosk, CompanyId = company.Id, Name = "Spare kiosk" },
                // Another company's kiosk claiming Ipswich's location id must never count.
                new Client { Id = otherKiosk, CompanyId = otherCompany.Id, Name = "Their arena", LocationId = ipswich.Id });
            await ctx.SaveChangesAsync();
        }

        return new Fixture(options, company, ipswich, wisbech, otherCompany, otherLocation, ipswichKiosk, wisbechKiosk, unassignedKiosk, otherKiosk);
    }

    private static DemandInsightsService ServiceFor(Fixture f, ITenantContext? tenant = null) =>
        new(SchedulingTestHelpers.GetFactory(f.Options), tenant ?? new TestTenant(f.Company.Id), new TestClock(Now), NullLogger<DemandInsightsService>.Instance);

    private static LocationScope AdminScope(Fixture f) => new(true, f.Ipswich.Id, f.Company.Id, "Play2Day Ipswich");

    private static DateTime Local(DateOnly day, int hour, int minute = 0) => RotaTime.ToUtc(day, new TimeOnly(hour, minute));

    private static async Task AddGameAsync(Fixture f, Guid clientId, DateTime playedAtUtc, int players = 6, int? companyId = null)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.GameResults.Add(new GameResult
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId ?? f.Company.Id,
            ClientId = clientId,
            PlayedAtUtc = playedAtUtc,
            DurationSeconds = 600,
            PlayerScores = [.. Enumerable.Range(1, players).Select(gun => new GameResultPlayerScore { Id = Guid.NewGuid(), GunId = gun, Score = 100 })]
        });
        await ctx.SaveChangesAsync();
    }

    private static async Task AddEntryAsync(Fixture f, Location location, DateTime inUtc, DateTime? outUtc, bool isActive = true)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.TimeEntries.Add(new TimeEntry
        {
            Id = Guid.NewGuid(),
            UserId = "amy",
            LocationId = location.Id,
            ClockInUtc = inUtc,
            ClockOutUtc = outUtc,
            IsActive = isActive,
            CreateByUserId = "amy"
        });
        await ctx.SaveChangesAsync();
    }

    private static async Task AddShiftAsync(Fixture f, Location location, DateTime startUtc, DateTime endUtc, bool published = true, bool isActive = true)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.Shifts.Add(new Shift
        {
            Id = Guid.NewGuid(),
            LocationId = location.Id,
            UserId = "amy",
            StartUtc = startUtc,
            EndUtc = endUtc,
            PublishedDateUtc = published ? startUtc.AddDays(-7) : null,
            IsActive = isActive,
            CreateByUserId = "manager",
            CreateDate = startUtc.AddDays(-8)
        });
        await ctx.SaveChangesAsync();
    }

    private static async Task<PartyBooking> AddPartyAsync(Fixture f, Location location, DateTime startUtc, DateTime endUtc,
        DateTime? laserUtc = null, int children = 12, PartyBookingStatus status = PartyBookingStatus.Booked,
        bool provisional = false, int? companyId = null, PrivateHireKind? hire = null)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId ?? f.Company.Id,
            LocationId = location.Id,
            StartUtc = startUtc,
            EndUtc = endUtc,
            LaserTagTimeUtc = laserUtc,
            HireKind = hire,
            PartyType = "Lazer + Play",
            ChildName = "Ava Testchild",
            ContactName = "Morgan Parent",
            ContactPhone = "07700 900123",
            ContactEmail = "morgan.parent@example.test",
            AllergyNotes = "Severe peanut allergy",
            Notes = "Wants the blue room",
            TotalPrice = 249.99m,
            DepositAmount = 50m,
            ExpectedChildren = children,
            ExpectedAdults = 6,
            Status = status,
            ExternalIsProvisional = provisional,
            CreateByUserId = "manager",
            CreateDate = startUtc.AddDays(-20)
        };
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();
        return party;
    }

    private static async Task SwitchOffAsync(Fixture f, CompanyFeature feature)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        await TestFeatures.SwitchOffForCompanyAsync(ctx, f.Company.Id, feature);
        await ctx.SaveChangesAsync();
    }

    // ---- Refusals ----

    [TestMethod]
    public async Task GetSummary_FailsForASystemCaller()
    {
        Fixture f = await SeedAsync();
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14));

        Result<InsightsSummary> result = await ServiceFor(f, new TestTenant(null, isSystem: true)).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(result.Data);
    }

    [TestMethod]
    public async Task GetSummary_FailsForAPlainStaffMember()
    {
        Fixture f = await SeedAsync();

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(SchedulingTestHelpers.StaffScopeFor(f.Ipswich), Week);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task GetSummary_FailsForAnotherCompanysLocation()
    {
        Fixture f = await SeedAsync();

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week with { LocationId = f.OtherLocation.Id });

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task GetSummary_FailsForABackwardsRange()
    {
        Fixture f = await SeedAsync();

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), new InsightsQuery(null, Monday, Monday.AddDays(-1)));

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public async Task GetSummary_FailsForARangeOverTheLimit()
    {
        Fixture f = await SeedAsync();
        DateOnly to = RotaTime.Today(Now);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), new InsightsQuery(null, to.AddDays(-InsightsQuery.MaxRangeDays), to));

        Assert.IsFalse(result.IsSuccess);
        StringAssert.Contains(result.Error, InsightsQuery.MaxRangeDays.ToString());
    }

    [TestMethod]
    public async Task GetSummary_AllowsARangeOfExactlyTheLimit()
    {
        Fixture f = await SeedAsync();
        DateOnly to = RotaTime.Today(Now);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), new InsightsQuery(null, to.AddDays(1 - InsightsQuery.MaxRangeDays), to));

        Assert.IsTrue(result.IsSuccess, result.Error);
    }

    [TestMethod]
    public async Task GetSummary_FailsForARangeEndingInTheFuture()
    {
        Fixture f = await SeedAsync();
        DateOnly today = RotaTime.Today(Now);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), new InsightsQuery(null, today, today.AddDays(1)));

        Assert.IsFalse(result.IsSuccess);
    }

    // ---- Which location ----

    [TestMethod]
    public async Task GetSummary_PinsAManagerToTheirOwnLocation()
    {
        Fixture f = await SeedAsync();
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14));
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday, 15));
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday, 16));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(
            SchedulingTestHelpers.ManagerScopeFor(f.Ipswich), Week with { LocationId = f.Wisbech.Id });

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(f.Ipswich.Id, result.Data!.LocationId);
        Assert.AreEqual(1, result.Data.Figures.Totals.Games);
    }

    [TestMethod]
    public async Task GetSummary_LetsAnAdminPickAnyLocationOfTheirCompany()
    {
        Fixture f = await SeedAsync();
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14));
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday, 15));
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday, 16));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week with { LocationId = f.Wisbech.Id });

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(f.Wisbech.Id, result.Data!.LocationId);
        Assert.AreEqual(2, result.Data.Figures.Totals.Games);
    }

    // ---- What counts ----

    [TestMethod]
    public async Task GetSummary_CountsOnlyGamesFromThisLocationsKiosks()
    {
        Fixture f = await SeedAsync();
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14), players: 8);
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday, 14));
        await AddGameAsync(f, f.UnassignedKiosk, Local(Monday, 14));
        await AddGameAsync(f, f.OtherCompanyKiosk, Local(Monday, 14), companyId: f.OtherCompany.Id);
        // Played on Ipswich's kiosk id but stamped with another company: refused.
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 15), companyId: f.OtherCompany.Id);
        // Outside the range.
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday.AddDays(-1), 14));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(1, result.Data!.Figures.Totals.Games);
        Assert.AreEqual(8, result.Data.Figures.Totals.Players);
        Assert.AreEqual(1, result.Data.KioskCount);
        Assert.AreEqual(1, result.Data.UnassignedKioskCount);
    }

    [TestMethod]
    public async Task GetSummary_CountsActiveClockedTimeAtThisLocation()
    {
        Fixture f = await SeedAsync();
        await AddEntryAsync(f, f.Ipswich, Local(Monday, 9), Local(Monday, 17));
        await AddEntryAsync(f, f.Ipswich, Local(Monday, 9), Local(Monday, 17), isActive: false);
        await AddEntryAsync(f, f.Wisbech, Local(Monday, 9), Local(Monday, 17));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(8m, result.Data!.Figures.Totals.ClockedHours);
    }

    [TestMethod]
    public async Task GetSummary_RunsAnOpenEntryUntilNow()
    {
        Fixture f = await SeedAsync();
        DateOnly today = RotaTime.Today(Now);
        await AddEntryAsync(f, f.Ipswich, Now.AddHours(-3), null);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), new InsightsQuery(null, today, today));

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(3m, result.Data!.Figures.Totals.ClockedHours);
    }

    [TestMethod]
    public async Task GetSummary_CountsOnlyActivePublishedShifts()
    {
        Fixture f = await SeedAsync();
        await AddShiftAsync(f, f.Ipswich, Local(Monday, 10), Local(Monday, 16));
        await AddShiftAsync(f, f.Ipswich, Local(Monday, 10), Local(Monday, 16), published: false);
        await AddShiftAsync(f, f.Ipswich, Local(Monday, 10), Local(Monday, 16), isActive: false);
        await AddShiftAsync(f, f.Wisbech, Local(Monday, 10), Local(Monday, 16));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(6m, result.Data!.Figures.Totals.RotaHours);
    }

    [TestMethod]
    public async Task GetSummary_UsesThisLocationsOpeningHours()
    {
        Fixture f = await SeedAsync();

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            ctx.LocationOpeningHours.AddRange(
                new LocationOpeningHours { LocationId = f.Ipswich.Id, DayOfWeek = DayOfWeek.Monday, OpensAt = new TimeOnly(10, 0), ClosesAt = new TimeOnly(18, 0), IsActive = true },
                new LocationOpeningHours { LocationId = f.Wisbech.Id, DayOfWeek = DayOfWeek.Tuesday, OpensAt = new TimeOnly(10, 0), ClosesAt = new TimeOnly(18, 0), IsActive = true });
            await ctx.SaveChangesAsync();
        }

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsTrue(result.Data!.HasOpeningHours);
        Assert.AreEqual(8, result.Data.Figures.Days.Sum(x => x.OpenHours));
        Assert.IsTrue(result.Data.Figures.Slots.All(x => x.Date.DayOfWeek == DayOfWeek.Monday));
    }

    [TestMethod]
    public async Task GetSummary_ReturnsZeroesForAnEmptyRange()
    {
        Fixture f = await SeedAsync();

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual(0, result.Data!.Figures.Totals.Games);
        Assert.AreEqual(0m, result.Data.Figures.Totals.ClockedHours);
        Assert.IsNull(result.Data.Figures.Totals.LabourHoursPerGame);
        Assert.IsFalse(result.Data.Figures.FlagsAvailable);
        Assert.AreEqual(7, result.Data.Figures.Days.Count);
        Assert.IsFalse(result.Data.HasOpeningHours);
    }

    // ---- Export ----

    [TestMethod]
    public async Task ExportCsv_WritesOneRowPerBusyHourWithNoNames()
    {
        Fixture f = await SeedAsync();
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 30));
        await AddEntryAsync(f, f.Ipswich, Local(Monday, 14), Local(Monday, 16));

        Result<InsightsExportFile> result = await ServiceFor(f).ExportCsvAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.AreEqual("text/csv", result.Data!.ContentType);
        StringAssert.EndsWith(result.Data.FileName, ".csv");

        string csv = Encoding.UTF8.GetString(result.Data.Content).TrimStart('﻿');
        string[] lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.AreEqual(string.Join(',', [.. InsightsExportBuilder.Header, .. InsightsExportBuilder.PartyHeader]), lines[0]);
        Assert.AreEqual(3, lines.Length);
        Assert.AreEqual("2026-10-05,Monday,14:00,Yes,,1,6,1.00,0.00,1.00,1,0,0,0", lines[1]);
        Assert.IsFalse(csv.Contains("amy", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task ExportCsv_FailsWhenTheSummaryIsRefused()
    {
        Fixture f = await SeedAsync();

        Result<InsightsExportFile> result = await ServiceFor(f, new TestTenant(null, isSystem: true)).ExportCsvAsync(AdminScope(f), Week);

        Assert.IsFalse(result.IsSuccess);
    }

    // ---- Parties ----

    [TestMethod]
    public async Task GetSummary_CountsOnlyBookedPartiesAtThisLocationOfThisCompany()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), children: 12);
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 16), Local(Monday, 18), children: 30, status: PartyBookingStatus.Cancelled);
        await AddPartyAsync(f, f.Wisbech, Local(Monday, 13), Local(Monday, 15), children: 40);
        // Another company's booking claiming Ipswich's location id must never count.
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), children: 50, companyId: f.OtherCompany.Id);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsTrue(result.Data!.HasPartyData);
        Assert.AreEqual(1, result.Data.Figures.Totals.Parties);
        Assert.AreEqual(12, result.Data.Figures.Totals.ExpectedChildren);
        Assert.AreEqual(12, result.Data.Figures.Slots.Single(x => x.Date == Monday && x.Hour == 14).ExpectedChildren);
        Assert.IsFalse(result.Data.Figures.Slots.Any(x => x.Hour == 16 && x.Parties > 0));
    }

    [TestMethod]
    public async Task GetSummary_CountsProvisionalImportedParties()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), provisional: true);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.AreEqual(1, result.Data!.Figures.Totals.Parties);
    }

    [TestMethod]
    public async Task GetSummary_PutsAGameAtTheLaserTimeDownToTheParty()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), laserUtc: Local(Monday, 14));
        // Recorded ten minutes after they start (DurationSeconds = 600): 14:05 is the party's, and
        // 14:50 is too long after it to be its second game.
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 15));
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 15, 0));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.AreEqual(2, result.Data!.Figures.Totals.Games);
        Assert.AreEqual(1, result.Data.Figures.Totals.PartyGames);
        Assert.AreEqual(1, result.Data.Figures.Totals.WalkInGames);
    }

    [TestMethod]
    public async Task GetSummary_GivesAPartyItsTwoGamesAndNoMore()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), laserUtc: Local(Monday, 14));
        // Games starting 14:00, 14:14 and 14:28, back to back.
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 10));
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 24));
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 38));

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.AreEqual(2, result.Data!.Figures.Totals.PartyGames);
        Assert.AreEqual(1, result.Data.Figures.Totals.WalkInGames);
    }

    [TestMethod]
    public async Task GetSummary_UsesTheLocationsLaserOffsetForPartiesWithoutATime()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15));
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 10));

        Result<InsightsSummary> before = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.AreEqual(0, before.Data!.Figures.Totals.PartyGames);
        Assert.AreEqual(1, before.Data.Figures.Totals.PartiesWithoutLaserTime);

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = f.Ipswich.Id, LaserTagOffsetMinutes = 60 });
            await ctx.SaveChangesAsync();
        }

        Result<InsightsSummary> after = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.AreEqual(1, after.Data!.Figures.Totals.PartyGames);
        Assert.AreEqual(0, after.Data.Figures.Totals.PartiesWithoutLaserTime);
    }

    [TestMethod]
    public async Task GetSummary_LeavesPartiesOutWhenTheCompanyDoesNotUseThem()
    {
        Fixture f = await SeedAsync();
        await SwitchOffAsync(f, CompanyFeature.Parties);
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), laserUtc: Local(Monday, 14));
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 15));

        // An Admin too: the server follows the company's switch, as the rota auto-build does.
        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        Assert.IsFalse(result.Data!.HasPartyData);
        Assert.AreEqual(0, result.Data.Figures.Totals.Parties);
        Assert.AreEqual(0, result.Data.Figures.Totals.PartyGames);
        Assert.AreEqual(1, result.Data.Figures.Totals.Games);
        Assert.IsTrue(result.Data.Figures.Cells.All(x => x.RateSamples == x.Samples));
    }

    // ---- Sessions ----

    private static async Task AddSessionAsync(Fixture f, Location location, DateTime startUtc, int children = 70, int? adults = 30, bool isActive = true, int? companyId = null)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.BookedSessions.Add(new BookedSession
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId ?? f.Company.Id,
            LocationId = location.Id,
            ExternalSource = "JustStepOnline",
            Name = "Open play",
            StartUtc = startUtc,
            EndUtc = startUtc.AddHours(2),
            Bookings = 40,
            Children = children,
            Adults = adults,
            IsActive = isActive
        });
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task GetSummary_CountsOnlySessionsStillOnAtThisLocationOfThisCompany()
    {
        Fixture f = await SeedAsync();
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13));
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13), children: 5, adults: null);
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13), isActive: false);
        await AddSessionAsync(f, f.Wisbech, Local(Monday, 13));
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13), companyId: f.OtherCompany.Id);

        InsightsSummary summary = (await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week)).Data!;

        Assert.IsTrue(summary.HasSessionData);
        Assert.AreEqual((2, 105), (summary.Figures.Totals.Sessions, summary.Figures.Totals.BookedPeople));
        Assert.AreEqual(105, summary.Figures.Slots.Single(x => x.Date == Monday && x.Hour == 14).BookedPeople);
    }

    [TestMethod]
    public async Task GetSummary_PutsSessionsInTheHolidayWeeksHours_AndCountsThemOnAClosedDay()
    {
        Fixture f = await SeedAsync();
        DateOnly tuesday = Monday.AddDays(1);

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            // Closes at 14:00 in term time and 20:00 in the holidays.
            ctx.LocationOpeningHours.AddRange(Enum.GetValues<DayOfWeek>().SelectMany(d => new[] { (OpeningHoursWeek.Usual, 14), (OpeningHoursWeek.Holiday, 20) }
                .Select(x => new LocationOpeningHours { LocationId = f.Ipswich.Id, Week = x.Item1, DayOfWeek = d, OpensAt = new TimeOnly(10, 0), ClosesAt = new TimeOnly(x.Item2, 0), IsActive = true })));
            await ctx.SaveChangesAsync();
        }

        await CloseAsync(f, f.Ipswich, Monday, tuesday, RotaHolidayKind.SchoolHoliday);
        await CloseAsync(f, f.Ipswich, tuesday, tuesday);
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 18));
        await AddSessionAsync(f, f.Ipswich, Local(tuesday, 18), children: 5, adults: null);

        InsightsFigures figures = (await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week)).Data!.Figures;

        CollectionAssert.AreEqual(new[] { 10, 0, 4 }, figures.Days.Take(3).Select(x => x.OpenHours).ToArray(), "Holiday week, closed, then term time.");
        Assert.AreEqual((2, 105), (figures.Totals.Sessions, figures.Totals.BookedPeople), "Booked sessions still count on a closed day.");

        InsightsCell evening = figures.Cells.Single(x => x.Day == DayOfWeek.Monday && x.Hour == 18);
        Assert.AreEqual(100, evening.BookedPeople, "18:00 is only open in the holidays.");
        Assert.IsFalse(figures.Cells.Any(x => x.Day == DayOfWeek.Tuesday && x.Hour == 18));
    }

    [TestMethod]
    public async Task GetSummary_LeavesSessionsOut_WhenPartiesIsOffOrNoneHaveStartedYet()
    {
        Fixture f = await SeedAsync();
        await AddSessionAsync(f, f.Ipswich, Local(Week.To.AddDays(1), 13));
        Assert.IsFalse((await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week)).Data!.HasSessionData);

        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13));
        await SwitchOffAsync(f, CompanyFeature.Parties);
        InsightsSummary off = (await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week)).Data!;

        Assert.IsFalse(off.HasSessionData);
        Assert.AreEqual(0, off.Figures.Totals.BookedPeople);
    }

    [TestMethod]
    public async Task GetReport_OnlyComparesSessions_WhenTheyWereBroughtInForThePeriodBefore()
    {
        Fixture f = await SeedAsync();
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13));
        Assert.IsFalse((await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!.HasSessionsBefore);

        await AddSessionAsync(f, f.Ipswich, Local(Monday.AddDays(-7), 13), children: 20, adults: 10);
        InsightsReport report = (await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!;

        Assert.IsTrue(report.HasSessionsBefore);
        Assert.AreEqual((100, 30), (report.Summary.Figures.Totals.BookedPeople, report.Previous.Totals.BookedPeople));
    }

    // One day is set against the same day a week earlier, which here is before any were brought in.
    [TestMethod]
    public async Task GetReport_OneDay_DoesntCompareSessionsWithADayBeforeTheFirst()
    {
        Fixture f = await SeedAsync();
        await AddSessionAsync(f, f.Ipswich, Local(Monday.AddDays(-4), 13));
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13));

        InsightsReport report = (await ServiceFor(f).GetReportAsync(AdminScope(f), new InsightsQuery(null, Monday, Monday))).Data!;

        Assert.IsTrue(report.Summary.HasSessionData);
        Assert.IsFalse(report.HasSessionsBefore);
    }

    [TestMethod]
    public async Task GetReport_BookingsAreThisLocationsOnly_AndNoneWithoutParties()
    {
        Fixture f = await SeedAsync();

        await using (ApplicationDbContext ctx = new(f.Options))
        {
            PartyBooking Party(Location location, DateTime startUtc, string? source, DateTime? bookedAt, PartyBookingStatus status = PartyBookingStatus.Booked) => new()
            {
                Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id, StartUtc = startUtc, EndUtc = startUtc.AddHours(2), Status = status,
                CreateDate = Local(Monday.AddDays(1), 9), ExternalSource = source, ExternalRef = source is null ? null : $"{Guid.NewGuid()}", ExternalBookedAtUtc = bookedAt
            };
            BookedSession Session(Location location, DateTime startUtc) => new()
            {
                Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id, ExternalSource = "JustStepOnline", Name = "Open play",
                StartUtc = startUtc, EndUtc = startUtc.AddHours(3), Bookings = 10, Children = 40, Adults = 20, Places = 120, Takings = 250
            };

            DateTime later = Local(Monday.AddDays(40), 11);
            ctx.PartyBookings.AddRange(
                Party(f.Ipswich, Local(Monday.AddDays(-60), 11), "JustStepOnline", null),
                Party(f.Ipswich, later, "JustStepOnline", Local(Monday, 20)),
                Party(f.Ipswich, later, null, null),
                Party(f.Ipswich, Local(Monday.AddDays(-300), 11), null, null),
                Party(f.Ipswich, later, "JustStepOnline", null),
                Party(f.Ipswich, later, "JustStepOnline", Local(Monday, 20), PartyBookingStatus.Cancelled),
                Party(f.Wisbech, later, "JustStepOnline", Local(Monday, 20)),
                Party(f.OtherLocation, later, "JustStepOnline", Local(Monday, 20)));
            ctx.BookedSessions.AddRange(Session(f.Ipswich, Local(Monday, 13)), Session(f.Wisbech, Local(Monday, 13)), Session(f.OtherLocation, Local(Monday, 13)));
            await ctx.SaveChangesAsync();
        }

        InsightsBookings bookings = (await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!.Bookings!;
        Assert.AreEqual((3m, 1, 250m), (bookings.PartiesMade!.Total, bookings.PartiesMade.Unknown, bookings.Takings!.Total));
        Assert.AreEqual(50, bookings.Fullness!.Times.Single().Percent);

        await SwitchOffAsync(f, CompanyFeature.Parties);
        Assert.IsNull((await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!.Bookings);
    }

    [TestMethod]
    public async Task ExportCsv_AddsBookedPeopleAtTheEnd()
    {
        Fixture f = await SeedAsync();
        await AddSessionAsync(f, f.Ipswich, Local(Monday, 13));

        string[] lines = Encoding.UTF8.GetString((await ServiceFor(f).ExportCsvAsync(AdminScope(f), Week)).Data!.Content).Split("\r\n");

        StringAssert.EndsWith(lines[0], ",Expected children,Booked into sessions");
        StringAssert.EndsWith(lines.Single(x => x.StartsWith("2026-10-05,Monday,14:00")), ",0,0,0,0,100");
    }

    [TestMethod]
    public async Task GetSummary_RefusesAManagerWhenInsightsIsSwitchedOff_ButNotAnAdmin()
    {
        Fixture f = await SeedAsync();
        await SwitchOffAsync(f, CompanyFeature.Insights);

        Result<InsightsSummary> manager = await ServiceFor(f).GetSummaryAsync(SchedulingTestHelpers.ManagerScopeFor(f.Ipswich), Week);
        Result<InsightsSummary> admin = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsFalse(manager.IsSuccess);
        Assert.IsTrue(admin.IsSuccess, admin.Error);
    }

    [TestMethod]
    public async Task ExportCsv_CarriesPartyCountsButNothingAboutWhoOrMoney()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 13), Local(Monday, 15), laserUtc: Local(Monday, 14), children: 14);
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 15));

        Result<InsightsExportFile> result = await ServiceFor(f).ExportCsvAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        string csv = Encoding.UTF8.GetString(result.Data!.Content).TrimStart('\uFEFF');
        string[] lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.AreEqual("Date,Day,Hour,Open,Part of day,Games,Players,Clocked hours,Rota hours,Games per staff hour,"
            + "Walk-in games,Party games,Parties on,Expected children", lines[0]);
        Assert.AreEqual("2026-10-05,Monday,14:00,Yes,,1,6,0.00,0.00,,0,1,1,14", lines.Single(x => x.StartsWith("2026-10-05,Monday,14:00")));

        foreach (string secret in new[] { "Ava", "Testchild", "Morgan", "07700", "example.test", "peanut", "blue room", "Lazer", "249", "50.00" })
        {
            Assert.IsFalse(csv.Contains(secret, StringComparison.OrdinalIgnoreCase), $"The export must not contain \"{secret}\".");
        }
    }

    [TestMethod]
    public async Task ExportCsv_KeepsTheOldColumnsWhenTheCompanyDoesNotUseParties()
    {
        Fixture f = await SeedAsync();
        await SwitchOffAsync(f, CompanyFeature.Parties);
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday, 14, 30));

        Result<InsightsExportFile> result = await ServiceFor(f).ExportCsvAsync(AdminScope(f), Week);

        string csv = Encoding.UTF8.GetString(result.Data!.Content).TrimStart('\uFEFF');
        Assert.AreEqual(string.Join(',', InsightsExportBuilder.Header), csv.Split("\r\n")[0]);
    }

    // ---- Closed days, and the period before ----

    private static async Task CloseAsync(Fixture f, Location location, DateOnly from, DateOnly to,
        RotaHolidayKind kind = RotaHolidayKind.Closed, bool isActive = true)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.RotaHolidays.Add(new RotaHoliday
        {
            Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id, Name = "Refit",
            Kind = kind, StartDate = from, EndDate = to, IsActive = isActive
        });
        await ctx.SaveChangesAsync();
    }

    private static async Task OpenEveryDayAsync(Fixture f, Location location)
    {
        await using ApplicationDbContext ctx = new(f.Options);
        ctx.LocationOpeningHours.AddRange(Enum.GetValues<DayOfWeek>().Select(d => new LocationOpeningHours
        {
            LocationId = location.Id, DayOfWeek = d, OpensAt = new TimeOnly(10, 0), ClosesAt = new TimeOnly(18, 0), IsActive = true
        }));
        await ctx.SaveChangesAsync();
    }

    [TestMethod]
    public async Task GetSummary_LeavesThisLocationsClosedDaysOutOfItsHours()
    {
        Fixture f = await SeedAsync();
        await OpenEveryDayAsync(f, f.Ipswich);
        await CloseAsync(f, f.Ipswich, Monday.AddDays(1), Monday.AddDays(2));
        await CloseAsync(f, f.Ipswich, Monday.AddDays(3), Monday.AddDays(3), RotaHolidayKind.BankHoliday);
        await CloseAsync(f, f.Ipswich, Monday.AddDays(4), Monday.AddDays(4), isActive: false);
        await CloseAsync(f, f.Wisbech, Monday, Monday);

        Result<InsightsSummary> result = await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week);

        Assert.IsTrue(result.IsSuccess, result.Error);
        CollectionAssert.AreEqual(new[] { 8, 0, 0, 8, 8, 8, 8 }, result.Data!.Figures.Days.Select(x => x.OpenHours).ToArray());
    }

    [TestMethod]
    public async Task GetReport_ComparesWithTheSameDaysBefore_AndMatchesTheSummary()
    {
        Fixture f = await SeedAsync();
        await OpenEveryDayAsync(f, f.Ipswich);
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday.AddDays(-20), 13));

        for (int day = -7; day < 7; day++)
        {
            for (int game = 0; game < (day < 0 ? 6 : 12); game++)
            {
                await AddGameAsync(f, f.IpswichKiosk, Local(Monday.AddDays(day), 13, 10 + game));
            }
        }

        // Closed on the Wednesday of the week before, so neither Wednesday counts.
        await CloseAsync(f, f.Ipswich, Monday.AddDays(-5), Monday.AddDays(-5));

        Result<InsightsReport> result = await ServiceFor(f).GetReportAsync(AdminScope(f), Week);
        InsightsSummary summary = (await ServiceFor(f).GetSummaryAsync(AdminScope(f), Week)).Data!;

        Assert.IsTrue(result.IsSuccess, result.Error);
        InsightsComparison comparison = result.Data!.Comparison;
        Assert.AreEqual(InsightsVerdict.More, comparison.Verdict);
        Assert.AreEqual(72, comparison.Now);
        Assert.AreEqual(36, comparison.Before);
        Assert.AreEqual(Monday.AddDays(-7), comparison.PreviousFrom);
        CollectionAssert.AreEqual(new[] { Monday.AddDays(-5) }, comparison.ClosedDays);
        Assert.AreEqual(summary.Figures.Totals, result.Data.Summary.Figures.Totals);
        Assert.AreEqual(84, summary.Figures.Totals.Games);
        Assert.AreEqual(42, result.Data.Previous.Totals.Games);
    }

    [TestMethod]
    public async Task GetReport_HasNoHistory_WhenTheKioskStartedAfterThePeriodBefore()
    {
        Fixture f = await SeedAsync();
        await OpenEveryDayAsync(f, f.Ipswich);
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday.AddDays(-3), 13));
        // Neither another location's games nor another company's say anything about this one.
        await AddGameAsync(f, f.WisbechKiosk, Local(Monday.AddDays(-60), 13));
        await AddGameAsync(f, f.OtherCompanyKiosk, Local(Monday.AddDays(-60), 13), companyId: f.OtherCompany.Id);

        InsightsReport report = (await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!;

        Assert.AreEqual(InsightsVerdict.NoHistory, report.Comparison.Verdict);
        Assert.AreEqual(Monday.AddDays(-3), report.Comparison.RecordedSince);
    }

    [TestMethod]
    public async Task GetReport_ComparesParties_WhereThereIsNoLaserTag()
    {
        Fixture f = await SeedAsync();
        await AddPartyAsync(f, f.Ipswich, Local(Monday.AddDays(-30), 12), Local(Monday.AddDays(-30), 14));
        await AddPartyAsync(f, f.Ipswich, Local(Monday.AddDays(-6), 12), Local(Monday.AddDays(-6), 14));
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 12), Local(Monday, 14));
        await AddPartyAsync(f, f.Ipswich, Local(Monday, 15), Local(Monday, 17));

        InsightsReport report = (await ServiceFor(f).GetReportAsync(AdminScope(f), Week)).Data!;

        Assert.AreEqual(InsightsMeasure.Parties, report.Comparison.Measure);
        Assert.AreEqual(InsightsVerdict.TooFew, report.Comparison.Verdict);
        Assert.AreEqual((2, 1), (report.Comparison.Now, report.Comparison.Before));
    }

    [TestMethod]
    public async Task GetReport_LeavesTodayOut()
    {
        Fixture f = await SeedAsync();
        await OpenEveryDayAsync(f, f.Ipswich);
        await AddGameAsync(f, f.IpswichKiosk, Local(Monday.AddDays(-60), 13));
        DateOnly today = Monday.AddDays(11);

        InsightsReport report = (await ServiceFor(f).GetReportAsync(AdminScope(f), new InsightsQuery(null, today.AddDays(-6), today))).Data!;

        Assert.AreEqual(today, report.Comparison.UnfinishedDay);
    }

    [TestMethod]
    public async Task GetReport_RefusesWhoeverTheSummaryRefuses()
    {
        Fixture f = await SeedAsync();

        Result<InsightsReport> result = await ServiceFor(f, new TestTenant(null, isSystem: true)).GetReportAsync(AdminScope(f), Week);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNull(result.Data);
    }
}
