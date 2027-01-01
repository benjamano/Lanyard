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
using Moq;

namespace Lanyard.Tests.Services.Parties;

// The parent's page, the guest's invitation, and staff's side of both.
[TestClass]
public class PartyPageTests
{
    private const string Manager = "manager";

    // Saturday 16 January 2027: winter, so venue time is UTC.
    private static readonly DateTime Start = new(2027, 1, 16, 12, 0, 0, DateTimeKind.Utc);

    private readonly DbContextOptions<ApplicationDbContext> _options = SchedulingTestHelpers.GetInMemoryOptions();
    private readonly TestClock _clock = new(Start.AddDays(-12));
    private readonly PartyDayEventBus _events = new();
    private Location _location = null!;
    private Guid _party;

    private LocationScope Scope => SchedulingTestHelpers.ManagerScopeFor(_location);

    private PartyPageService Staff => new(SchedulingTestHelpers.GetFactory(_options), _clock, NullLogger<PartyPageService>.Instance);

    private PublicPartyPageService Public =>
        new(SchedulingTestHelpers.GetFactory(_options), Mock.Of<IPartyScheduleProvider>(), _events, new PartyRoomAssigner(_clock, NullLogger<PartyRoomAssigner>.Instance), _clock,
            NullLogger<PublicPartyPageService>.Instance);

    private PartyBookingService Bookings => new(SchedulingTestHelpers.GetFactory(_options));

    [TestInitialize]
    public async Task SetupAsync()
    {
        (_, _location) = await SchedulingTestHelpers.SeedCompanyAsync(_options);

        await using ApplicationDbContext ctx = new(_options);
        List<LocationFeatureSetting> switches = await ctx.LocationFeatureSettings.Where(x => x.LocationId == _location.Id).ToListAsync();
        ctx.LocationFeatureSettings.RemoveRange(switches);
        ctx.LocationFeatureSettings.AddRange(
            new LocationFeatureSetting { LocationId = _location.Id, Feature = CompanyFeature.Parties, IsEnabled = true },
            new LocationFeatureSetting { LocationId = _location.Id, Feature = CompanyFeature.PartyPages, IsEnabled = true });
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = _location.CompanyId,
            LocationId = _location.Id,
            StartUtc = Start,
            EndUtc = Start.AddHours(2),
            ChildName = "Noah Doyle",
            ChildAgeTurning = 6,
            ContactName = "Megan Doyle",
            ContactPhone = "07700 900871",
            ExpectedChildren = 12,
            ExpectedAdults = 9,
            AllergyNotes = "Sesame",
            Notes = "Cake in the fridge",
            CreateDate = Start.AddDays(-40)
        };
        ctx.PartyBookings.Add(party);
        await ctx.SaveChangesAsync();
        _party = party.Id;
    }

    private async Task<PartyLinkView> SendAsync()
    {
        Result<PartyLinkView> link = await Staff.SendLinkAsync(Scope, _party, Manager);
        Assert.IsTrue(link.IsSuccess, link.Error);

        return link.Data!;
    }

    private async Task<PartyBooking> ChangeAsync(Action<ApplicationDbContext, PartyBooking>? change = null)
    {
        await using ApplicationDbContext ctx = new(_options);
        PartyBooking party = await ctx.PartyBookings.SingleAsync(x => x.Id == _party);
        change?.Invoke(ctx, party);
        await ctx.SaveChangesAsync();

        return party;
    }

    private async Task<ParentPartyPage?> OpenAsync(string token) => (await Public.GetParentPageAsync(token)).Data!.Party;

    private static ParentAnswers Answers(int children = 14, int adults = 9, bool? allergies = false, string? text = null, bool agrees = false) =>
        new(children, adults, allergies, text, agrees);

    [TestMethod]
    public async Task ParentPage_ShowsThePartyByFirstName_AndTheInvitationShowsLess()
    {
        PartyLinkView link = await SendAsync();

        ParentPartyPage page = (await OpenAsync(link.ParentToken))!;
        Assert.AreEqual("Noah", page.FirstName);
        Assert.AreEqual(12, page.Children);
        Assert.IsFalse(page.IsConfirmed);
        Assert.IsFalse(page.AllergiesGiven, "What staff wrote down isn't something the parent gave here.");
        Assert.AreEqual(new DateTime(2027, 1, 14, 18, 0, 0, DateTimeKind.Utc), page.ChangesCloseUtc);

        PartyInvitation invitation = (await Public.GetInvitationAsync(link.InviteToken)).Data!.Party!;
        Assert.AreEqual("Noah", invitation.FirstName);
    }

    [TestMethod]
    public async Task Confirming_MoreChildrenThanTheRoomHolds_MovesTheParty()
    {
        await using (ApplicationDbContext ctx = new(_options))
        {
            PartyRoom small = new() { Id = Guid.NewGuid(), LocationId = _location.Id, Name = "Party Room 1", MaxChildren = 20 };
            PartyRoom big = new() { Id = Guid.NewGuid(), LocationId = _location.Id, Name = "Party Room 2", SortOrder = 1, MaxChildren = 45 };
            ctx.PartyRooms.AddRange(small, big);
            ctx.PartyLocationSettings.Add(new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = _location.Id, AutoRoomEnabled = true });
            ctx.PartyRoomRules.Add(new PartyRoomRule { CompanyId = _location.CompanyId, LocationId = _location.Id, AllOthers = true, RoomIds = [small.Id, big.Id] });
            await ctx.SaveChangesAsync();
        }

        PartyLinkView link = await SendAsync();

        Assert.IsTrue((await Public.ConfirmAsync(link.ParentToken, Answers(children: 14))).IsSuccess);
        Assert.AreEqual("Party Room 1", (await ChangeAsync()).Room);

        Assert.IsTrue((await Public.ConfirmAsync(link.ParentToken, Answers(children: 24))).IsSuccess);
        Assert.AreEqual("Party Room 2", (await ChangeAsync()).Room);
    }

    [TestMethod]
    public async Task EachLink_OpensOnlyItsOwnPage()
    {
        PartyLinkView link = await SendAsync();

        Assert.IsNull(await OpenAsync(link.InviteToken));
        Assert.IsNull((await Public.GetInvitationAsync(link.ParentToken)).Data!.Party);
        Assert.IsFalse((await Public.ConfirmAsync(link.InviteToken, Answers(children: 99))).IsSuccess);
        Assert.AreEqual(12, (await ChangeAsync()).ExpectedChildren);
    }

    [TestMethod]
    public async Task Confirming_PutsTheAnswersOnTheBooking_AndTellsOpenScreens()
    {
        PartyLinkView link = await SendAsync();
        int told = 0;
        _events.OnChanged += x => told += x == _location.Id ? 1 : 0;

        Result<bool> saved = await Public.ConfirmAsync(link.ParentToken, Answers(allergies: true, text: "Egg\r\n dairy ", agrees: true));

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        PartyBooking party = await ChangeAsync();
        Assert.AreEqual(14, party.ExpectedChildren);
        Assert.AreEqual("Sesame; Egg, dairy", party.AllergyNotes);
        Assert.AreEqual("Cake in the fridge", party.Notes);
        Assert.AreEqual(1, told);

        PartyLinkView now = (await Staff.GetLinkAsync(Scope, _party)).Data!;
        Assert.AreEqual(12, now.BookedChildren);
        Assert.AreEqual(14, now.Children);
        Assert.AreEqual("Egg, dairy", now.Allergies);

        ParentPartyPage page = (await OpenAsync(link.ParentToken))!;
        Assert.IsTrue(page.IsConfirmed && page.AllergiesGiven);
    }

    [TestMethod]
    public async Task ChangingAnswers_KeepsReplacesOrRemovesOnlyTheParentsAllergies()
    {
        PartyLinkView link = await SendAsync();
        await Public.ConfirmAsync(link.ParentToken, Answers(allergies: true, text: "Egg", agrees: true));

        // Yes with the box left empty means nothing has changed.
        Assert.IsTrue((await Public.ConfirmAsync(link.ParentToken, Answers(children: 15, allergies: true))).IsSuccess);
        Assert.AreEqual("Sesame; Egg", (await ChangeAsync()).AllergyNotes);

        await Public.ConfirmAsync(link.ParentToken, Answers(allergies: true, text: "Nuts", agrees: true));
        Assert.AreEqual("Sesame; Nuts", (await ChangeAsync()).AllergyNotes);

        await Public.ConfirmAsync(link.ParentToken, Answers(allergies: false));
        Assert.AreEqual("Sesame", (await ChangeAsync()).AllergyNotes, "A parent can't take off what staff wrote down.");

        await using ApplicationDbContext ctx = new(_options);
        PartyParentLink saved = await ctx.PartyParentLinks.SingleAsync();
        Assert.IsNull(saved.AllergyNotes);
        Assert.IsNull(saved.AllergyConsentUtc);
        Assert.AreEqual(12, saved.BookedChildren, "The booked number is from before the first answer.");
    }

    [TestMethod]
    public async Task Allergies_NeedTheAgreementTicked_AndNothingIsAssumed()
    {
        PartyLinkView link = await SendAsync();

        foreach (ParentAnswers answers in new[]
        {
            Answers(allergies: null),
            Answers(allergies: true),
            Answers(allergies: true, text: "Egg"),
            Answers(allergies: true, text: new string('x', 501), agrees: true),
            Answers(children: 0),
            Answers(children: 5000),
            Answers(adults: -1)
        })
        {
            Assert.IsFalse((await Public.ConfirmAsync(link.ParentToken, answers)).IsSuccess, answers.ToString());
        }

        PartyBooking party = await ChangeAsync();
        Assert.AreEqual(12, party.ExpectedChildren);
        Assert.AreEqual("Sesame", party.AllergyNotes);
    }

    [TestMethod]
    public async Task Changes_CloseAtTheDeadline_ButThePageStaysOpen()
    {
        PartyLinkView link = await SendAsync();

        _clock.UtcNow = Start.Date.AddDays(-2).AddHours(18).AddSeconds(-1);
        Assert.IsTrue((await Public.ConfirmAsync(link.ParentToken, Answers())).IsSuccess);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsFalse((await Public.ConfirmAsync(link.ParentToken, Answers(children: 20))).IsSuccess);
        Assert.IsTrue((await OpenAsync(link.ParentToken))!.IsLocked);
        Assert.AreEqual(14, (await ChangeAsync()).ExpectedChildren);
    }

    [TestMethod]
    public async Task BothLinks_StopWhenThePartysDayIsOver()
    {
        PartyLinkView link = await SendAsync();

        _clock.UtcNow = Start.Date.AddDays(1).AddSeconds(-1);
        Assert.IsNotNull(await OpenAsync(link.ParentToken));

        _clock.Advance(TimeSpan.FromSeconds(1));
        PartyPageView<ParentPartyPage> ended = (await Public.GetParentPageAsync(link.ParentToken)).Data!;
        Assert.IsNull(ended.Party);
        Assert.IsNotNull(ended.Venue, "They can still ring the venue.");
        Assert.IsNull((await Public.GetInvitationAsync(link.InviteToken)).Data!.Party);
        Assert.IsFalse((await Staff.SendLinkAsync(Scope, _party, Manager)).IsSuccess);
    }

    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("off")]
    [DataRow("parties off")]
    [DataRow("closed")]
    [DataRow("hire")]
    [DataRow("turned off")]
    public async Task BothLinks_Stop(string why)
    {
        PartyLinkView link = await SendAsync();

        await ChangeAsync((ctx, party) =>
        {
            switch (why)
            {
                case "cancelled": party.Status = PartyBookingStatus.Cancelled; break;
                case "off": ctx.LocationFeatureSettings.Single(x => x.LocationId == _location.Id && x.Feature == CompanyFeature.PartyPages).IsEnabled = false; break;
                case "parties off": ctx.LocationFeatureSettings.Single(x => x.LocationId == _location.Id && x.Feature == CompanyFeature.Parties).IsEnabled = false; break;
                case "closed": ctx.Locations.Single(x => x.Id == _location.Id).IsActive = false; break;
                case "hire": party.HireKind = PrivateHireKind.PlayOnly; break;
            }
        });

        if (why == "turned off")
        {
            Assert.IsTrue((await Staff.TurnOffAsync(Scope, _party, Manager)).IsSuccess);
        }

        Assert.IsNull(await OpenAsync(link.ParentToken));
        Assert.IsNull((await Public.GetInvitationAsync(link.InviteToken)).Data!.Party);
        Assert.IsFalse((await Public.ConfirmAsync(link.ParentToken, Answers())).IsSuccess);
        Assert.AreEqual(12, (await ChangeAsync()).ExpectedChildren);
    }

    [TestMethod]
    public async Task ANewLink_HasNewCodes_AndKeepsWhatTheParentConfirmed()
    {
        PartyLinkView first = await SendAsync();
        Assert.AreEqual(first.ParentToken, (await SendAsync()).ParentToken, "Sending again uses the same link.");
        await Public.ConfirmAsync(first.ParentToken, Answers(allergies: true, text: "Egg", agrees: true));

        await Staff.TurnOffAsync(Scope, _party, Manager);
        PartyLinkView second = await SendAsync();

        Assert.AreNotEqual(first.ParentToken, second.ParentToken);
        Assert.AreNotEqual(first.InviteToken, second.InviteToken);
        Assert.IsTrue((await OpenAsync(second.ParentToken))!.IsConfirmed);

        await Public.ConfirmAsync(second.ParentToken, Answers(allergies: true, text: "Nuts", agrees: true));
        Assert.AreEqual("Sesame; Nuts", (await ChangeAsync()).AllergyNotes);
    }

    [TestMethod]
    public async Task WhatTheParentSaid_StaysTheirs_WhenTheBookingChangesLater()
    {
        PartyLinkView link = await SendAsync();
        Assert.IsNull(link.Children);
        Assert.IsFalse(link.IsLocked);
        await Public.ConfirmAsync(link.ParentToken, Answers());
        await ChangeAsync((_, party) => party.ExpectedChildren = 20);

        Assert.AreEqual(14, (await Staff.GetLinkAsync(Scope, _party)).Data!.Children);

        _clock.UtcNow = Start.AddDays(-1);
        Assert.IsTrue((await SendAsync()).IsLocked);
    }

    [TestMethod]
    public async Task Staff_OnlyReachTheirOwnLocationsParties()
    {
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(_options, "Other Co", "Elsewhere");
        await SendAsync();

        foreach (LocationScope scope in new[] { SchedulingTestHelpers.ManagerScopeFor(other), SchedulingTestHelpers.StaffScopeFor(_location) })
        {
            Assert.IsFalse((await Staff.GetLinkAsync(scope, _party)).IsSuccess);
            Assert.IsFalse((await Staff.SendLinkAsync(scope, _party, "someone")).IsSuccess);
            Assert.IsFalse((await Staff.TurnOffAsync(scope, _party, "someone")).IsSuccess);
            Assert.IsFalse((await Staff.GetPreviewAsync(scope, _location.Id)).IsSuccess);
        }
    }

    [TestMethod]
    public async Task ABookingFormOpenedBeforeTheParentAnswered_CantOverwriteTheirAnswer()
    {
        PartyBooking opened = (await Bookings.GetBookingAsync(Scope, _party)).Data!;
        PartyLinkView link = await SendAsync();
        await Public.ConfirmAsync(link.ParentToken, Answers(allergies: true, text: "Egg", agrees: true));

        Assert.IsFalse((await Bookings.SaveBookingAsync(Scope, opened, Manager)).IsSuccess);
        Assert.AreEqual("Sesame; Egg", (await ChangeAsync()).AllergyNotes);

        PartyBooking fresh = (await Bookings.GetBookingAsync(Scope, _party)).Data!;
        fresh.Room = "Party room 2";
        Result<PartyBooking> saved = await Bookings.SaveBookingAsync(Scope, fresh, Manager);
        Assert.IsTrue(saved.IsSuccess, saved.Error);
    }

    [TestMethod]
    public async Task ABookingFormOpenedBeforeTheParentAnswered_CanStillChangeSomethingElse()
    {
        PartyBooking opened = (await Bookings.GetBookingAsync(Scope, _party)).Data!;
        PartyBooking mine = opened.Copy();
        PartyLinkView link = await SendAsync();
        await Public.ConfirmAsync(link.ParentToken, Answers(allergies: true, text: "Egg", agrees: true));

        mine.ContactPhone = "07700 900999";
        Result<PartyBooking> saved = await Bookings.SaveBookingAsync(Scope, mine, Manager, opened);

        Assert.IsTrue(saved.IsSuccess, saved.Error);
        PartyBooking now = await ChangeAsync();
        Assert.AreEqual("07700 900999", now.ContactPhone);
        Assert.AreEqual("Sesame; Egg", now.AllergyNotes);
    }

    [TestMethod]
    [DataRow(null, null, "Egg", "Egg")]
    [DataRow("Egg", "Egg", null, null)]
    [DataRow("Egg; Sesame", "Egg", "Nuts", "Sesame; Nuts")]
    [DataRow("Sesame; Egg (severe)", "Egg", "Nuts", "Sesame; Egg (severe); Nuts")]
    [DataRow("Dairy; Nuts; Egg", "Nuts", null, "Dairy; Egg")]
    [DataRow("Reggie: nuts", "Egg", null, "Reggie: nuts")]
    public void ReplacingTheParentsAllergies_NeverTouchesAnythingElse(string? notes, string? previous, string? next, string? expected) =>
        Assert.AreEqual(expected, PartyPageRules.ReplaceParentAllergies(notes, previous, next));

    [TestMethod]
    public void Times_AreTheVenuesOwn_InSummerToo()
    {
        // 22:30 UTC on 9 July is 23:30 at the venue, so the links last until its midnight.
        Assert.AreEqual(new DateTime(2027, 7, 9, 23, 0, 0, DateTimeKind.Utc), PartyPageRules.LinksEndUtc(new DateTime(2027, 7, 9, 22, 30, 0, DateTimeKind.Utc)));
        Assert.AreEqual(new DateTime(2027, 7, 8, 17, 0, 0, DateTimeKind.Utc), PartyPageRules.ChangesCloseUtc(new DateTime(2027, 7, 10, 11, 0, 0, DateTimeKind.Utc), 2));
    }
}
