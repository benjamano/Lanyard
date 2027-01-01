using Lanyard.Application.Services.BookingImport;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.OperationsAlerts;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.OperationsAlerts;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Postgres;

// Somebody else changes a booking after it has been loaded to be changed, but before that is saved.
// Each test makes the other change at exactly that moment.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresBookingSaveTests
{
    private static readonly LocationScope Scope = SchedulingTestHelpers.AdminScope;

    private static async Task<(Location Location, PartyBooking Party)> SeedAsync(PostgresTestDatabase db, Action<PartyBooking>? with = null, bool automaticRooms = false)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        DateTime now = DateTime.UtcNow;
        Company company = new() { Name = "Parties", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Companies.Add(company);
        await ctx.SaveChangesAsync();
        Location location = new() { CompanyId = company.Id, Name = "Riverside", IsActive = true, CreateDate = now, UpdateDate = now };
        ctx.Locations.Add(location);
        await ctx.SaveChangesAsync();

        ctx.LocationFeatureSettings.AddRange(
            new LocationFeatureSetting { LocationId = location.Id, Feature = CompanyFeature.Parties, IsEnabled = true },
            new LocationFeatureSetting { LocationId = location.Id, Feature = CompanyFeature.PartyPages, IsEnabled = true });
        PartyBooking party = Party(location);
        with?.Invoke(party);
        ctx.PartyBookings.Add(party);

        if (automaticRooms)
        {
            PartyRoom room = new() { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Party Room 1", CreateDate = now };
            ctx.PartyRooms.Add(room);
            ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = location.Id, AutoRoomEnabled = true, UpdateDate = now });
            ctx.PartyRoomRules.Add(new PartyRoomRule { CompanyId = company.Id, LocationId = location.Id, AllOthers = true, RoomIds = [room.Id], UpdateDate = now });
        }

        await ctx.SaveChangesAsync();

        return (location, party);
    }

    private static PartyBooking Party(Location location) => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = location.CompanyId,
        LocationId = location.Id,
        PartyType = "Play",
        ChildName = "Ava",
        ContactName = "Sam Lee",
        ContactPhone = "01234 567890",
        ExpectedChildren = 12,
        StartUtc = DateTime.UtcNow.Date.AddDays(30).AddHours(11),
        EndUtc = DateTime.UtcNow.Date.AddDays(30).AddHours(13),
        CreateDate = DateTime.UtcNow
    };

    private static PartyRoomAssigner Assigner() => new(TimeProvider.System, NullLogger<PartyRoomAssigner>.Instance);

    private static PartyBookingService Bookings(DbContextOptions<ApplicationDbContext> options) => new(SchedulingTestHelpers.GetFactory(options), roomAssigner: Assigner());

    // The options a service under test uses, so that the other change lands just before its save.
    private static (DbContextOptions<ApplicationDbContext> Options, JustBefore Hook) Meanwhile(PostgresTestDatabase db, Guid partyId, Action<PartyBooking> change)
    {
        JustBefore hook = new(async () =>
        {
            await using ApplicationDbContext other = db.CreateContext();
            PartyBooking party = await other.PartyBookings.SingleAsync(x => x.Id == partyId);
            change(party);
            party.UpdateDate = DateTime.UtcNow;
            await other.SaveChangesAsync();
        });

        return (new DbContextOptionsBuilder<ApplicationDbContext>(db.Options).AddInterceptors(hook).Options, hook);
    }

    private static async Task<PartyBooking> ReadAsync(PostgresTestDatabase db, Guid partyId)
    {
        await using ApplicationDbContext ctx = db.CreateContext();

        return await ctx.PartyBookings.AsNoTracking().SingleAsync(x => x.Id == partyId);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SavingAForm_KeepsWhatSomeoneElseChangedInTheMeantime(bool automaticRooms)
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, PartyBooking party) = await SeedAsync(db, automaticRooms: automaticRooms);
        PartyBooking opened = await ReadAsync(db, party.Id);
        PartyBooking changed = opened.Copy();
        changed.ContactPhone = "01234 999999";

        // One change while the form is open, and another while it's being saved.
        await using (ApplicationDbContext other = db.CreateContext())
        {
            PartyBooking same = await other.PartyBookings.SingleAsync(x => x.Id == party.Id);
            (same.AllergyNotes, same.Notes, same.UpdateDate) = ("Nuts", "Cake at 2", DateTime.UtcNow);
            await other.SaveChangesAsync();
        }

        (DbContextOptions<ApplicationDbContext> options, JustBefore hook) = Meanwhile(db, party.Id, x => (x.AllergyNotes, x.DepositPaidUtc) = ("Nuts and egg", DateTime.UtcNow));

        Result<PartyBooking> saved = await Bookings(options).SaveBookingAsync(Scope, changed, "me", opened);

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.IsTrue(hook.HasRun);
        PartyBooking after = await ReadAsync(db, party.Id);
        Assert.AreEqual("Nuts and egg", after.AllergyNotes);
        Assert.AreEqual("Cake at 2", after.Notes);
        Assert.IsNotNull(after.DepositPaidUtc);
        Assert.AreEqual("01234 999999", after.ContactPhone);
    }

    [TestMethod]
    public async Task SavingAForm_IsRefused_WhenTheSameThingWasChangedInTheMeantime()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, PartyBooking party) = await SeedAsync(db);
        PartyBooking opened = await ReadAsync(db, party.Id);
        PartyBooking changed = opened.Copy();
        changed.AllergyNotes = "Egg";
        (DbContextOptions<ApplicationDbContext> options, _) = Meanwhile(db, party.Id, x => x.AllergyNotes = "Nuts");

        Result<PartyBooking> saved = await Bookings(options).SaveBookingAsync(Scope, changed, "me", opened);

        Assert.IsFalse(saved.IsSuccess);
        Assert.DoesNotContain("Nuts", saved.Error!, "An agent gets this message, and is never told what the allergies are.");
        Assert.AreEqual("Nuts", (await ReadAsync(db, party.Id)).AllergyNotes);
        Assert.AreEqual("Egg", changed.AllergyNotes, "What was typed is still there.");
    }

    [TestMethod]
    public async Task APayment_IsRecorded_WhenTheBookingChangesInTheMeantime()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, PartyBooking party) = await SeedAsync(db);
        (DbContextOptions<ApplicationDbContext> options, _) = Meanwhile(db, party.Id, x => x.Notes = "Cake at 2");

        Result<PartyBooking> paid = await Bookings(options).SetBalancePaidAsync(Scope, party.Id, true, "me");

        Assert.IsTrue(paid.IsSuccess, paid.Error);
        PartyBooking after = await ReadAsync(db, party.Id);
        Assert.IsNotNull(after.BalancePaidUtc);
        Assert.AreEqual("Cake at 2", after.Notes);
    }

    [TestMethod]
    public async Task SettingRoomsAutomatically_StillSaves_WhenAnotherPartyItMovesChangesInTheMeantime()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (Location location, PartyBooking waiting) = await SeedAsync(db, x => x.RoomSource = PartyRoomSource.Automatic, automaticRooms: true);
        (DbContextOptions<ApplicationDbContext> options, JustBefore hook) = Meanwhile(db, waiting.Id, x => x.Notes = "Cake at 2");
        PartyBooking added = Party(location);
        (added.Id, added.StartUtc, added.EndUtc) = (Guid.Empty, added.StartUtc.AddHours(4), added.EndUtc.AddHours(4));

        Result<PartyBooking> saved = await Bookings(options).SaveBookingAsync(Scope, added, "me");

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        Assert.IsTrue(hook.HasRun);
        PartyBooking after = await ReadAsync(db, waiting.Id);
        Assert.AreEqual("Party Room 1", after.Room);
        Assert.AreEqual("Cake at 2", after.Notes);
        await using ApplicationDbContext ctx = db.CreateContext();
        Assert.AreEqual(2, await ctx.PartyBookings.CountAsync(), "Trying again doesn't book it twice.");
    }

    [TestMethod]
    public async Task AParentsAnswers_KeepAnAllergyStaffAddInTheMeantime()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (_, PartyBooking party) = await SeedAsync(db);
        Result<PartyLinkView> link = await new PartyPageService(SchedulingTestHelpers.GetFactory(db.Options), TimeProvider.System, NullLogger<PartyPageService>.Instance).SendLinkAsync(Scope, party.Id, "me");
        Assert.IsTrue(link.IsSuccess, link.Error);
        (DbContextOptions<ApplicationDbContext> options, _) = Meanwhile(db, party.Id, x => x.AllergyNotes = "Nuts");
        PublicPartyPageService page = new(SchedulingTestHelpers.GetFactory(options), Mock.Of<IPartyScheduleProvider>(), new PartyDayEventBus(), Assigner(), TimeProvider.System, NullLogger<PublicPartyPageService>.Instance);

        Result<bool> confirmed = await page.ConfirmAsync(link.Data!.ParentToken, new ParentAnswers(14, 3, true, "Egg", true));

        Assert.IsTrue(confirmed.IsSuccess, confirmed.Error);
        PartyBooking after = await ReadAsync(db, party.Id);
        Assert.Contains("Nuts", after.AllergyNotes!);
        Assert.Contains("Egg", after.AllergyNotes!);
        Assert.AreEqual(14, after.ExpectedChildren);
    }

    [TestMethod]
    public async Task TheImport_KeepsTheEmailSomeoneTypesInTheMeantime_AndCountsThePartyOnce()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        (Location location, PartyBooking party) = await SeedAsync(db, x => (x.ExternalSource, x.ExternalRef) = (BookingImportService.Source, "1"));
        (DbContextOptions<ApplicationDbContext> options, JustBefore hook) = Meanwhile(db, party.Id, x => (x.ContactEmail, x.Notes) = ("typed@example.com", "Cake at 2"));
        DateOnly day = RotaTime.LocalDate(party.StartUtc);
        ExternalBookingDto dto = new("1", day, new TimeOnly(12, 0), new TimeOnly(14, 0), "Play", "Sam Lee", "01234 567890", "Ava", day.AddYears(-7), 20, 180m, 50m, 130m, false) { ContactEmail = "imported@example.com" };
        Mock<IJustStepClient> client = new();
        client.Setup(x => x.FetchBookingsAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyList<ExternalBookingDto>>.Ok([dto]));
        client.Setup(x => x.FetchBookedDatesAsync(It.IsAny<JustStepVisit>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<IReadOnlyDictionary<string, DateTime>>.Ok(new Dictionary<string, DateTime>()));
        ISystemDbContextFactory factory = SchedulingTestHelpers.GetFactory(options);
        BookingImportService import = new(factory, factory, client.Object,
            new OperationsAlertWriter(factory, new RecordingNotificationDispatcher(), new OperationsAlertEventBus(), TimeProvider.System, NullLogger<OperationsAlertWriter>.Instance),
            new NoProtection(), TimeProvider.System, NullLogger<BookingImportService>.Instance, roomAssigner: Assigner());
        Assert.IsTrue((await import.SaveSettingsAsync(Scope, new BookingImportSettingsInput(location.Id, true, "venue@example.com", "secret-password", 1, 7, 23), "admin")).IsSuccess);

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            await ctx.BookingImportSettings.ExecuteUpdateAsync(x => x.SetProperty(s => s.ImportEmail, true));
        }

        BookingImportRunView run = await import.RunImportAsync(location.CompanyId, location.Id, BookingImportTrigger.Scheduled);

        Assert.IsTrue(hook.HasRun);
        Assert.AreEqual(BookingImportRunStatus.Success, run.Status, run.Error);
        Assert.AreEqual(1, run.Updated);
        PartyBooking after = await ReadAsync(db, party.Id);
        Assert.AreEqual("typed@example.com", after.ContactEmail);
        Assert.AreEqual("Cake at 2", after.Notes);
        Assert.AreEqual(20, after.ExpectedChildren);
    }

    private sealed class NoProtection : IDataProtector, IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }

    // Runs once, before the first save that changes a booking.
    private sealed class JustBefore(Func<Task> action) : SaveChangesInterceptor
    {
        public bool HasRun { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!HasRun && eventData.Context!.ChangeTracker.Entries<PartyBooking>().Any(x => x.State is EntityState.Modified or EntityState.Added))
            {
                HasRun = true;
                await action();
            }

            return result;
        }
    }
}
