using System.Text.Json;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DataAccess.Tenancy;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// Deleting allergy notes can't be undone, so this compares every column of every party and link before
// and after: only the notes of parties over 30 days old may differ.
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresAllergyRetentionTests
{
    private static readonly DateTime Now = new(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static async Task<Guid> AddAsync(ApplicationDbContext ctx, Location location, DateTime endUtc, string? allergies, Action<PartyBooking>? change = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            LocationId = location.Id,
            StartUtc = endUtc.AddHours(-2),
            EndUtc = endUtc,
            ChildName = "Noah",
            ContactName = "Megan",
            ContactPhone = "07700 900871",
            ContactEmail = "megan@example.com",
            ExpectedChildren = 14,
            ExpectedAdults = 9,
            AllergyNotes = allergies,
            Notes = "Nut allergy written in the wrong box",
            TotalPrice = 180,
            CreateDate = endUtc.AddDays(-20),
            UpdateDate = endUtc.AddDays(-3),
            UpdateByUserId = "manager"
        };
        change?.Invoke(party);
        ctx.PartyBookings.Add(party);
        ctx.PartyParentLinks.Add(new PartyParentLink
        {
            Id = Guid.NewGuid(),
            CompanyId = location.CompanyId,
            PartyBookingId = party.Id,
            ParentToken = PartyPageRules.NewToken(),
            InviteToken = PartyPageRules.NewToken(),
            SentUtc = endUtc.AddDays(-10),
            ConfirmedUtc = endUtc.AddDays(-3),
            BookedChildren = 12,
            AllergyNotes = allergies,
            AllergiesGiven = allergies is not null,
            AllergyConsentUtc = allergies is null ? null : endUtc.AddDays(-3)
        });

        if (allergies is not null)
        {
            PartyBookingRequest request = new() { PartyBookingId = party.Id, CompanyId = location.CompanyId };
            request.SetText(allergies);
            request.MarkRead(endUtc.AddDays(-3), "manager");
            ctx.PartyBookingRequests.Add(request);
        }

        await ctx.SaveChangesAsync();

        return party.Id;
    }

    // Everything but the notes, as text, so a column added later is compared too.
    private static async Task<(Dictionary<Guid, string?> Notes, Dictionary<Guid, string?> LinkNotes, string Others)> ReadAsync(PostgresTestDatabase db)
    {
        await using ApplicationDbContext ctx = db.CreateContext();
        List<PartyBooking> parties = await ctx.PartyBookings.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        List<PartyParentLink> links = await ctx.PartyParentLinks.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        Dictionary<Guid, string?> notes = parties.ToDictionary(x => x.Id, x => x.AllergyNotes);
        Dictionary<Guid, string?> linkNotes = links.ToDictionary(x => x.PartyBookingId, x => x.AllergyNotes);
        parties.ForEach(x => x.AllergyNotes = null);
        links.ForEach(x => x.AllergyNotes = null);

        return (notes, linkNotes, JsonSerializer.Serialize(parties) + JsonSerializer.Serialize(links));
    }

    [TestMethod]
    public async Task Purge_ClearsAllergiesOfPartiesOver30DaysOld_AndNothingElse()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();
        Guid recent, justUnder, justOver, old, cancelled, elsewhere, upcoming, hire;

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Company a = new() { Name = "Company A", IsActive = true }, b = new() { Name = "Company B", IsActive = true };
            Location here = new() { Name = "Here", CompanyId = 0, Company = a, IsActive = true }, there = new() { Name = "There", CompanyId = 0, Company = b, IsActive = false };
            ctx.Locations.AddRange(here, there);
            await ctx.SaveChangesAsync();

            upcoming = await AddAsync(ctx, here, Now.AddDays(4), "Egg");
            recent = await AddAsync(ctx, here, Now.AddDays(-29), "Egg");
            justUnder = await AddAsync(ctx, here, Now.AddDays(-30).AddMinutes(1), "Egg");
            justOver = await AddAsync(ctx, here, Now.AddDays(-30).AddMinutes(-1), "Egg");
            old = await AddAsync(ctx, here, Now.AddYears(-2), "Egg; dairy");
            cancelled = await AddAsync(ctx, here, Now.AddDays(-31), "Egg", x => x.Status = PartyBookingStatus.Cancelled);
            hire = await AddAsync(ctx, here, Now.AddDays(-31), "Egg", x => (x.HireKind, x.ChildName) = (PrivateHireKind.PlayOnly, string.Empty));
            elsewhere = await AddAsync(ctx, there, Now.AddDays(-31), "Egg");
            await AddAsync(ctx, here, Now.AddDays(-40), null);
        }

        var before = await ReadAsync(db);
        AllergyRetentionHostedService service = new(new SystemDbContextFactory(db.Options), new TestClock(Now), NullLogger<AllergyRetentionHostedService>.Instance);

        Assert.AreEqual(5, await service.PurgeAsync(CancellationToken.None));

        var after = await ReadAsync(db);
        Assert.AreEqual(before.Others, after.Others, "Something other than the allergy notes changed.");

        foreach (Dictionary<Guid, string?> notes in new[] { after.Notes, after.LinkNotes })
        {
            Assert.IsTrue(new[] { upcoming, recent, justUnder }.All(x => notes[x] == "Egg"), "A party under 30 days old lost its allergies.");
            Assert.IsTrue(new[] { justOver, old, cancelled, elsewhere, hire }.All(x => notes[x] is null), "Old allergies were kept.");
        }

        await using (ApplicationDbContext ctx = db.CreateContext())
        {
            Dictionary<Guid, PartyBookingRequest> requests = await ctx.PartyBookingRequests.AsNoTracking().ToDictionaryAsync(x => x.PartyBookingId);
            Assert.IsTrue(new[] { upcoming, recent, justUnder }.All(x => requests[x].Text == "Egg" && requests[x].ReadUtc is not null), "A party under 30 days old lost its request.");
            Assert.IsTrue(new[] { justOver, old, cancelled, elsewhere, hire }.All(x => requests[x].Text is null && requests[x].ReadUtc is null), "Old requests were kept.");
        }

        Assert.AreEqual(0, await service.PurgeAsync(CancellationToken.None), "A second run has nothing left to do.");
    }
}
