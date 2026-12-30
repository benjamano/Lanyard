using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyLaserGameServiceTests : PartyLaserGameTestBase
{
    private static readonly PartyCertificateChoice TopScore = new(PartyCertificateFor.TopScore);

    private LocationScope Me => SchedulingTestHelpers.StaffScopeFor(Here);

    private static Guid[] Ids(IEnumerable<PartyLaserGameView> games) => [.. games.Select(x => x.GameId)];

    private async Task<PartyLaserGames> GetAsync(PartyBooking party) => Ok(await Service().GetAsync(Me, party.Id));

    private async Task<PartyLaserGames> AddAsync(PartyBooking party, params Guid[] games) => Ok(await Service().AddAsync(Me, party.Id, games, Staff));

    private async Task<string[]> PrintedAsync(PartyBooking party, PartyCertificateChoice choice) =>
        [.. Ok(await Service().GetCertificatesAsync(Me, party.Id, choice)).Items.Select(x => $"{x.Title} {x.GunName} {x.Score}")];

    [TestMethod]
    public async Task GetAsync_SuggestsThePartysGames_AndListsTheOthersPlayedAroundIt()
    {
        PartyBooking party = await AddPartyAsync();
        Guid before = await AddGameAsync(-20), first = await AddGameAsync(2), second = await AddGameAsync(15), later = await AddGameAsync(60);
        await AddGameAsync(-45);
        await AddGameAsync(155);
        await AddGameAsync(5, (1, Team.Red, 0));

        PartyLaserGames games = await GetAsync(party);

        CollectionAssert.AreEqual(new[] { first, second }, Ids(games.Suggested));
        CollectionAssert.AreEqual(new[] { before, later }, Ids(games.Others));
        Assert.AreEqual(0, games.Added.Count);
        Assert.AreEqual("Red won", games.Suggested[0].Result);
        Assert.AreEqual(2, games.Suggested[0].Players);
        Assert.AreEqual(0, (await LinksAsync()).Count, "Looking adds nothing.");
    }

    [TestMethod]
    public async Task GetAsync_OnlyUsesGamesFromThePartysOwnLocation()
    {
        PartyBooking party = await AddPartyAsync();
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(Options, "Elsewhere", "Leeds");
        await AddGameAsync(await AddKioskAsync(other), 2, null);
        Guid unplaced = await AddGameAsync(await AddKioskAsync(Here, placed: false), 3, null);

        // With one location, a kiosk that was never given one is there.
        CollectionAssert.AreEqual(new[] { unplaced }, Ids((await GetAsync(party)).Suggested));

        await using (ApplicationDbContext ctx = new(Options))
        {
            ctx.Locations.Add(new Location { CompanyId = Here.CompanyId, Name = "Colchester", IsActive = true });
            await ctx.SaveChangesAsync();
        }

        Assert.IsTrue((await GetAsync(party)).IsEmpty, "It could be at either now.");
    }

    [TestMethod]
    public async Task AddThenRemove_KeepsWhoDidIt_AndTellsOpenPages()
    {
        PartyBooking party = await AddPartyAsync();
        Guid first = await AddGameAsync(2), second = await AddGameAsync(15), third = await AddGameAsync(28);
        List<int> told = [];
        Events.OnChanged += told.Add;

        PartyLaserGames after = await AddAsync(party, first, second, first);
        CollectionAssert.AreEqual(new[] { first, second }, Ids(after.Added));
        Assert.AreEqual(0, after.Suggested.Count);
        CollectionAssert.AreEqual(new[] { third }, Ids(after.Others));
        Assert.IsFalse(after.Added[0].IsAutomatic);

        await AddAsync(party, first);
        Assert.AreEqual(2, (await LinksAsync()).Count, "Adding it again changes nothing.");

        after = Ok(await Service().RemoveAsync(Me, party.Id, [first], "staff-2"));
        CollectionAssert.AreEqual(new[] { second }, Ids(after.Added));
        CollectionAssert.DoesNotContain(Ids(after.Suggested), first);
        CollectionAssert.Contains(Ids(after.Others), first);

        PartyLaserGame removed = (await LinksAsync()).Single(x => !x.IsActive);
        Assert.AreEqual((Staff, "staff-2"), (removed.AddedByUserId, removed.RemovedByUserId));

        CollectionAssert.AreEqual(new[] { first, second }, Ids((await AddAsync(party, first)).Added), "It can be put back.");
        Assert.AreEqual(4, told.Count);
        Assert.IsTrue(told.All(x => x == Here.Id));
    }

    [TestMethod]
    public async Task UndoingAnAdd_SuggestsTheGameAgain_ButNotOneStaffHadRemoved()
    {
        PartyBooking party = await AddPartyAsync();
        Guid first = await AddGameAsync(2), second = await AddGameAsync(15);

        await AddAsync(party, first, second);
        PartyLaserGames after = Ok(await Service().RemoveAsync(Me, party.Id, [first, second], Staff, undo: true));
        Assert.AreEqual(0, after.Added.Count);
        CollectionAssert.AreEqual(new[] { first, second }, Ids(after.Suggested));

        await AddAsync(party, first);
        Ok(await Service().RemoveAsync(Me, party.Id, [first], Staff));
        await AddAsync(party, first);
        after = Ok(await Service().RemoveAsync(Me, party.Id, [first], Staff, undo: true));
        CollectionAssert.DoesNotContain(Ids(after.Suggested), first);
    }

    [TestMethod]
    public async Task AddAsync_RefusesAGameThatWasntPlayedThereAroundTheParty()
    {
        PartyBooking party = await AddPartyAsync();
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(Options, "Elsewhere", "Leeds");
        Guid own = await AddGameAsync(2), elsewhere = await AddGameAsync(await AddKioskAsync(other), 2, null), yesterday = await AddGameAsync(-1440);

        foreach (Guid wrong in new[] { elsewhere, yesterday, Guid.NewGuid() })
        {
            Assert.IsFalse((await Service().AddAsync(Me, party.Id, [own, wrong], Staff)).IsSuccess);
        }

        Assert.AreEqual(0, (await LinksAsync()).Count);
    }

    [TestMethod]
    public async Task EveryMethod_RefusesStaffFromAnotherLocationOrCompany()
    {
        PartyBooking party = await AddPartyAsync();
        Guid game = await AddGameAsync(2);
        await AddAsync(party, game);

        await using ApplicationDbContext ctx = new(Options);
        Location sister = new() { CompanyId = Here.CompanyId, Name = "Colchester", IsActive = true };
        ctx.Locations.Add(sister);
        await ctx.SaveChangesAsync();
        (_, Location elsewhere) = await SchedulingTestHelpers.SeedCompanyAsync(Options, "Elsewhere", "Leeds");

        foreach (LocationScope scope in new[] { sister, elsewhere }.SelectMany(x => new[] { SchedulingTestHelpers.StaffScopeFor(x), SchedulingTestHelpers.ManagerScopeFor(x) }))
        {
            Assert.IsFalse((await Service().GetAsync(scope, party.Id)).IsSuccess);
            Assert.IsFalse((await Service().AddAsync(scope, party.Id, [game], Staff)).IsSuccess);
            Assert.IsFalse((await Service().RemoveAsync(scope, party.Id, [game], Staff)).IsSuccess);
            Assert.IsFalse((await Service().GetCertificatesAsync(scope, party.Id, TopScore)).IsSuccess);
        }

        Assert.IsTrue((await LinksAsync()).Single().IsActive);
        Assert.IsTrue((await Service().GetAsync(SchedulingTestHelpers.AdminScope, party.Id)).IsSuccess);

        SwitchedOn = false;
        Assert.IsFalse((await Service().GetAsync(Me, party.Id)).IsSuccess);
        Assert.IsFalse((await Service().GetCertificatesAsync(SchedulingTestHelpers.AdminScope, party.Id, TopScore)).IsSuccess);
    }

    [TestMethod]
    public async Task OneGame_CanBeAtTwoParties_AndEachSaysSo()
    {
        PartyBooking isla = await AddPartyAsync(), poppy = await AddPartyAsync(x => x.ChildName = "Poppy");
        Guid game = await AddGameAsync(2);
        await AddAsync(poppy, game);

        CollectionAssert.AreEqual(new[] { "Poppy's party" }, (await GetAsync(isla)).Suggested.Single().AlsoAt.ToArray());

        await AddAsync(isla, game);
        Assert.AreEqual(2, (await LinksAsync()).Count(x => x.IsActive));

        Ok(await Service().RemoveAsync(Me, isla.Id, [game], Staff));
        CollectionAssert.AreEqual(new[] { game }, Ids((await GetAsync(poppy)).Added));

        await AddAsync(isla, game);
        await ChangePartyAsync(isla.Id, x => x.Status = PartyBookingStatus.Cancelled);
        Assert.AreEqual(0, (await GetAsync(poppy)).Added.Single().AlsoAt.Count);
    }

    [TestMethod]
    public async Task CancelledParty_HasNoGamesOrCertificate_UntilItsReinstated()
    {
        PartyBooking party = await AddPartyAsync();
        Guid game = await AddGameAsync(2);
        await AddAsync(party, game);

        await ChangePartyAsync(party.Id, x => x.Status = PartyBookingStatus.Cancelled);
        Assert.IsTrue((await GetAsync(party)).IsEmpty);
        Assert.IsFalse((await Service().AddAsync(Me, party.Id, [game], Staff)).IsSuccess);
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, TopScore)).IsSuccess);

        await ChangePartyAsync(party.Id, x => x.Status = PartyBookingStatus.Booked);
        CollectionAssert.AreEqual(new[] { game }, Ids((await GetAsync(party)).Added));
    }

    [TestMethod]
    public async Task MovedParty_LeavesItsGamesBehindOnAnotherDay_ButNotOnTheSameOne()
    {
        PartyBooking party = await AddPartyAsync();
        Guid game = await AddGameAsync(2);
        await AddAsync(party, game);

        await ChangePartyAsync(party.Id, x => (x.StartUtc, x.EndUtc) = (Noon.AddHours(4), Noon.AddHours(6)));
        CollectionAssert.AreEqual(new[] { game }, Ids((await GetAsync(party)).Added));

        await ChangePartyAsync(party.Id, x => (x.StartUtc, x.EndUtc) = (Noon.AddDays(7), Noon.AddDays(7).AddHours(2)));
        Assert.IsTrue((await GetAsync(party)).IsEmpty);
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, TopScore)).IsSuccess);
    }

    [TestMethod]
    public async Task PartyOver30DaysOld_HasNoGames_EvenBeforeTheyAreDeleted()
    {
        PartyBooking party = await AddPartyAsync();
        await AddAsync(party, await AddGameAsync(2));

        Clock.Advance(TimeSpan.FromDays(31));

        Assert.IsTrue((await GetAsync(party)).IsEmpty);
    }

    [TestMethod]
    [DataRow(PrivateHireKind.LaserTagOnly, PartyRoomSource.NotChosen)]
    [DataRow(PrivateHireKind.LaserTagAndPlay, PartyRoomSource.NotChosen)]
    [DataRow(null, PartyRoomSource.WholeVenue)]
    public async Task HireOfTheArena_HasEveryGame_AndTheTopScoreAcrossAllOfThem(PrivateHireKind? kind, PartyRoomSource room)
    {
        await SetAsync(x => (x.LaserPartyWords, x.LaserGamesPerParty) = ("shoot", 1));
        PartyBooking hire = await AddPartyAsync(x => (x.HireKind, x.RoomSource, x.PartyType, x.EndUtc) = (kind, room, "Exclusive hire", Noon.AddHours(3)));
        List<Guid> played = [];

        for (int i = 0; i < 12; i++)
        {
            played.Add(await AddGameAsync(i * 15, (1, Team.Red, 100 + i), (2, Team.Green, i == 11 ? 900 : 50)));
        }

        Clock.Advance(TimeSpan.FromHours(2));
        CollectionAssert.AreEqual(played, Ids((await GetAsync(hire)).Suggested));
        CollectionAssert.AreEqual(played, Ids((await AddAsync(hire, [.. played])).Added));
        CollectionAssert.AreEqual(new[] { "Top score! Gun 2 900" }, await PrintedAsync(hire, TopScore));
    }

    [TestMethod]
    public async Task GetAsync_StopsSuggesting_OnceStaffHaveAddedEnough()
    {
        PartyBooking party = await AddPartyAsync();
        await AddGameAsync(2);
        await AddGameAsync(15);
        Guid third = await AddGameAsync(60), fourth = await AddGameAsync(75);

        PartyLaserGames games = await AddAsync(party, third, fourth);

        Assert.AreEqual(0, games.Suggested.Count);
        Assert.AreEqual(2, games.Others.Count);
    }

    [TestMethod]
    public async Task Certificates_TakeEachGunsBestScore_NamedAsTheGunIsNow()
    {
        await using (ApplicationDbContext ctx = new(Options))
        {
            ctx.LaserGuns.Add(new LaserGun { Id = Guid.NewGuid(), CompanyId = Here.CompanyId, LocationId = Here.Id, GunNumber = 4, Name = "Hawk", IsActive = true });
            await ctx.SaveChangesAsync();
        }

        PartyBooking party = await AddPartyAsync();
        Guid first = await AddGameAsync(2, (4, Team.Green, 300), (7, Team.Red, 250), (8, Team.Red, -20)), second = await AddGameAsync(15, (4, Team.Red, 200), (7, Team.Red, 280), (9, Team.Green, -5));
        PartyLaserGames games = await AddAsync(party, first, second);

        CollectionAssert.AreEqual(new[] { "Hawk 300", "Gun 7 280" }, games.Guns.Select(x => $"{x.GunName} {x.Score}").ToArray());
        CollectionAssert.AreEqual(new[] { "Top score! Hawk 300" }, await PrintedAsync(party, TopScore));
        CollectionAssert.AreEqual(new[] { "Top score for Red! Gun 7 280", "Top score for Green! Hawk 300" }, await PrintedAsync(party, new(PartyCertificateFor.TopOfEachTeam)));
        CollectionAssert.AreEqual(new[] { "Well played! Gun 7 280" }, await PrintedAsync(party, new(PartyCertificateFor.OneGun, second, 7)));
        CollectionAssert.AreEqual(new[] { "Top score! Hawk 300" }, await PrintedAsync(party, new(PartyCertificateFor.OneGun, first, 4)));
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, new(PartyCertificateFor.OneGun, first, 8))).IsSuccess);
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, new(PartyCertificateFor.OneGun))).IsSuccess);
    }

    [TestMethod]
    public async Task Certificates_GiveATieOneEach()
    {
        PartyBooking party = await AddPartyAsync();
        Guid first = await AddGameAsync(2, (1, Team.Red, 300), (2, Team.Red, 300), (3, Team.Green, 100)), second = await AddGameAsync(15, (1, Team.Red, 300), (3, Team.Green, 90), (5, Team.Green, 100));
        await AddAsync(party, first, second);

        CollectionAssert.AreEqual(new[] { "Top score! Gun 1 300", "Top score! Gun 2 300" }, await PrintedAsync(party, TopScore));
        CollectionAssert.AreEqual(
            new[] { "Top score for Red! Gun 1 300", "Top score for Red! Gun 2 300", "Top score for Green! Gun 3 100", "Top score for Green! Gun 5 100" },
            await PrintedAsync(party, new(PartyCertificateFor.TopOfEachTeam)));
    }

    [TestMethod]
    public async Task Certificates_HaveNoTeams_WhenEveryGameWasSolo()
    {
        PartyBooking party = await AddPartyAsync();
        await AddAsync(party, await AddGameAsync(Kiosk, 2, GameMode.StandardSolo, (1, Team.Red, 300), (2, Team.Red, 200)));

        Assert.AreEqual(0, (await GetAsync(party)).TeamTopScores.Count);
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, new(PartyCertificateFor.TopOfEachTeam))).IsSuccess);
        Assert.AreEqual("Gun 1 won", (await GetAsync(party)).Added.Single().Result);
    }

    [TestMethod]
    public async Task Certificates_WaitForLateScores_ThenUseTheCorrectedOnes()
    {
        Clock.Advance(Noon.AddMinutes(12).AddSeconds(10) - Clock.GetUtcNow().UtcDateTime);
        PartyBooking party = await AddPartyAsync();
        Guid game = await AddGameAsync(2, (1, Team.Red, 100), (2, Team.Green, 90));
        PartyLaserGames games = await AddAsync(party, game);

        Assert.AreEqual(Noon.AddMinutes(12).AddSeconds(30), games.ScoresFinalUtc);
        Assert.IsFalse((await Service().GetCertificatesAsync(Me, party.Id, TopScore)).IsSuccess);

        // What GameResultService does when the box sends the final scores.
        await using (ApplicationDbContext ctx = new(Options))
        {
            (await ctx.GameResultPlayerScores.SingleAsync(x => x.GameResultId == game && x.GunId == 2)).Score = 140;
            await ctx.SaveChangesAsync();
        }

        Clock.Advance(TimeSpan.FromSeconds(20));
        CollectionAssert.AreEqual(new[] { "Top score! Gun 2 140" }, await PrintedAsync(party, TopScore));
    }

    [TestMethod]
    public async Task HirePastMidnight_KeepsTheGamesFromBothDays()
    {
        PartyBooking hire = await AddPartyAsync(x => (x.HireKind, x.StartUtc, x.EndUtc) = (PrivateHireKind.LaserTagOnly, Noon.AddHours(10), Noon.AddHours(13)));
        Guid late = await AddGameAsync(660), later = await AddGameAsync(750);

        Clock.Advance(TimeSpan.FromHours(13));
        await AddAsync(hire, late, later);

        CollectionAssert.AreEqual(new[] { late, later }, Ids((await GetAsync(hire)).Added));
    }
}
