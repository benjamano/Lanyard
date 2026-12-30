using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Shared.Enum;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyLaserGameAutoAddTests : PartyLaserGameTestBase
{
    // A new one each time, as after a restart: it remembers nothing itself.
    private Task<int> RunAsync() =>
        new PartyLaserGameAutoAddHostedService(SchedulingTestHelpers.GetFactory(Options), Events, Clock, NullLogger<PartyLaserGameAutoAddHostedService>.Instance).RunAsync(CancellationToken.None);

    private Task SwitchOnAsync(string? words = "shoot", int games = 2) => SetAsync(x =>
        (x.AddLaserGamesAutomatically, x.LaserPartyWords, x.LaserGamesPerParty, x.LaserGamesAddedUntilUtc) = (true, words, games, Noon.AddHours(-1)));

    private async Task<Guid[]> AddedAsync(PartyBooking party) =>
        [.. (await LinksAsync()).Where(x => x.IsActive && x.PartyBookingId == party.Id).Select(x => x.GameResultId)];

    [TestMethod]
    public async Task AddsThePartysGames_OnceHoweverOftenItRuns()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync();
        Guid first = await AddGameAsync(2), second = await AddGameAsync(15);
        await AddGameAsync(28);
        List<int> told = [];
        Events.OnChanged += told.Add;

        Assert.AreEqual(2, await RunAsync());
        Assert.AreEqual(0, await RunAsync());

        CollectionAssert.AreEquivalent(new[] { first, second }, await AddedAsync(party));
        Assert.IsTrue((await LinksAsync()).All(x => x.IsAutomatic && x.AddedByUserId is null && x.CompanyId == Here.CompanyId));
        CollectionAssert.AreEqual(new[] { Here.Id }, told);
        Assert.IsTrue((await Service().GetAsync(SchedulingTestHelpers.StaffScopeFor(Here), party.Id)).Data!.Added.All(x => x.IsAutomatic));
    }

    [TestMethod]
    public async Task DoesNothing_WhereItIsSwitchedOff()
    {
        await SetAsync(x => (x.LaserPartyWords, x.LaserGamesAddedUntilUtc) = ("shoot", Noon.AddHours(-1)));
        await AddPartyAsync();
        await AddGameAsync(2);

        Assert.AreEqual(0, await RunAsync());

        await SwitchOnAsync();

        await using (ApplicationDbContext ctx = new(Options))
        {
            ctx.LocationFeatureSettings.RemoveRange(ctx.LocationFeatureSettings.Where(x => x.Feature == CompanyFeature.Parties));
            await ctx.SaveChangesAsync();
        }

        Assert.AreEqual(0, await RunAsync(), "Parties are off there.");
    }

    [TestMethod]
    public async Task WaitsForLateScores_ThenAddsEachGameAsItFinishes()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync();
        await AddGameAsync(2);

        Clock.Advance(Noon.AddMinutes(12).AddSeconds(30) - Clock.GetUtcNow().UtcDateTime);
        Assert.AreEqual(0, await RunAsync());

        Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.AreEqual(1, await RunAsync());

        await AddGameAsync(15);
        Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.AreEqual(1, await RunAsync());
        Assert.AreEqual(2, (await AddedAsync(party)).Length);
    }

    [TestMethod]
    public async Task NeverPutsBackAGameStaffRemoved_AndTakesThePartysNextOneInstead()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync();
        Guid wrong = await AddGameAsync(0), first = await AddGameAsync(13);
        await RunAsync();
        Assert.IsTrue((await Service().RemoveAsync(SchedulingTestHelpers.StaffScopeFor(Here), party.Id, [wrong], Staff)).IsSuccess);

        // Even if it looked at the same games again.
        await SetAsync(x => x.LaserGamesAddedUntilUtc = Noon.AddHours(-1));
        Guid second = await AddGameAsync(26);
        Assert.AreEqual(1, await RunAsync());

        CollectionAssert.AreEquivalent(new[] { first, second }, await AddedAsync(party));
    }

    [TestMethod]
    public async Task LeavesAGameTwoPartiesCouldHavePlayed_WhateverTypeTheOtherIs()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync();
        await AddPartyAsync(x => x.ChildName = "Poppy");
        await AddGameAsync(2);
        Assert.AreEqual(0, await RunAsync());

        // A hire at the same time, though the party's words match and the hire's don't.
        await ChangePartyAsync(party.Id, x => x.HireKind = PrivateHireKind.LaserTagOnly);
        await AddGameAsync(15);
        Assert.AreEqual(0, await RunAsync());
    }

    [TestMethod]
    public async Task LeavesAGameAnybodyHasAlreadyAdded()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync(), earlier = await AddPartyAsync(x => (x.PartyType, x.StartUtc) = ("Play", Noon.AddHours(-1)));
        Guid game = await AddGameAsync(2);
        Assert.IsTrue((await Service().AddAsync(SchedulingTestHelpers.StaffScopeFor(Here), earlier.Id, [game], Staff)).IsSuccess);

        Assert.AreEqual(0, await RunAsync());
        Assert.AreEqual(0, (await AddedAsync(party)).Length);
    }

    [TestMethod]
    public async Task WithoutWords_OnlyAddsToPartiesWithTheArena()
    {
        await SwitchOnAsync(words: null);
        PartyBooking party = await AddPartyAsync();
        await AddGameAsync(2);
        Assert.AreEqual(0, await RunAsync());

        await ChangePartyAsync(party.Id, x => x.RoomSource = PartyRoomSource.WholeVenue);
        await SwitchOnAsync(words: null);
        Assert.AreEqual(1, await RunAsync());
    }

    [TestMethod]
    [DataRow(PrivateHireKind.LaserTagOnly, 12)]
    [DataRow(PrivateHireKind.LaserTagAndPlay, 12)]
    [DataRow(PrivateHireKind.PlayOnly, 0)]
    public async Task AddsEveryGameToALaserHire_AndNoneToAPlayOnlyOne(PrivateHireKind kind, int expected)
    {
        await SwitchOnAsync(games: 1);
        PartyBooking hire = await AddPartyAsync(x => (x.HireKind, x.RoomSource, x.EndUtc) = (kind, PartyRoomSource.WholeVenue, Noon.AddHours(3)));

        for (int i = 0; i < 12; i++)
        {
            await AddGameAsync(i * 15);
        }

        Clock.Advance(TimeSpan.FromHours(2));
        await RunAsync();
        Assert.AreEqual(expected, (await AddedAsync(hire)).Length);
    }

    [TestMethod]
    public async Task UsesTheNewTimes_WhenAPartyIsDelayedOrMoved()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync(x => (x.DelayMinutes, x.DelayStartUtc) = (45, x.StartUtc));
        await AddGameAsync(2);
        Guid delayed = await AddGameAsync(46);
        await RunAsync();
        CollectionAssert.AreEqual(new[] { delayed }, await AddedAsync(party));

        await ChangePartyAsync(party.Id, x => (x.StartUtc, x.EndUtc) = (Noon.AddHours(3), Noon.AddHours(5)));
        await AddGameAsync(75);
        Guid moved = await AddGameAsync(181);
        Clock.Advance(TimeSpan.FromHours(3));
        await RunAsync();
        CollectionAssert.AreEquivalent(new[] { delayed, moved }, await AddedAsync(party));
    }

    [TestMethod]
    public async Task AfterALongTimeSwitchedOff_GoesBackADayAtMost()
    {
        await SwitchOnAsync();
        await SetAsync(x => x.LaserGamesAddedUntilUtc = Noon.AddDays(-60));
        PartyBooking old = await AddPartyAsync(x => (x.StartUtc, x.EndUtc) = (Noon.AddDays(-2), Noon.AddDays(-2).AddHours(2))), today = await AddPartyAsync();
        await AddGameAsync((-2 * 24 * 60) + 2);
        Guid game = await AddGameAsync(2);

        Assert.AreEqual(1, await RunAsync());
        Assert.AreEqual(0, (await AddedAsync(old)).Length);
        CollectionAssert.AreEqual(new[] { game }, await AddedAsync(today));
    }

    [TestMethod]
    public async Task LeavesAGameWhoseAddingWasUndone()
    {
        await SwitchOnAsync();
        PartyBooking party = await AddPartyAsync();
        Guid game = await AddGameAsync(2);
        Ok(await Service().AddAsync(SchedulingTestHelpers.StaffScopeFor(Here), party.Id, [game], Staff));
        Ok(await Service().RemoveAsync(SchedulingTestHelpers.StaffScopeFor(Here), party.Id, [game], Staff, undo: true));

        Assert.AreEqual(0, await RunAsync());
    }

    [TestMethod]
    public async Task IgnoresCancelledParties()
    {
        await SwitchOnAsync();
        await AddPartyAsync(x => x.Status = PartyBookingStatus.Cancelled);
        await AddGameAsync(2);

        Assert.AreEqual(0, await RunAsync());
    }

    [TestMethod]
    public async Task SwitchingItOn_StartsFromThen_AndSavingAgainDoesNotStartOver()
    {
        PartySettingsService settings = new(SchedulingTestHelpers.GetFactory(Options));
        PartyLaserSettings on = new(" Shoot , shoot,laser ", 2, true);
        DateTime before = DateTime.UtcNow;

        PartyLaserSettings saved = Ok(await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(Here), Here.Id, on, "manager"));
        Assert.AreEqual(new PartyLaserSettings("Shoot, laser", 2, true), saved);

        await using ApplicationDbContext ctx = new(Options);
        DateTime from = (await ctx.PartyLocationSettings.AsNoTracking().SingleAsync()).LaserGamesAddedUntilUtc!.Value;
        Assert.IsTrue(from >= before);

        Ok(await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(Here), Here.Id, on with { GamesPerParty = 1 }, "manager"));
        Assert.AreEqual(from, (await ctx.PartyLocationSettings.AsNoTracking().SingleAsync()).LaserGamesAddedUntilUtc);
    }

    [TestMethod]
    public async Task SaveLaserSettings_IsForManagersThere_AndChecksTheNumber()
    {
        PartySettingsService settings = new(SchedulingTestHelpers.GetFactory(Options));
        (_, Location other) = await SchedulingTestHelpers.SeedCompanyAsync(Options, "Elsewhere", "Leeds");
        PartyLaserSettings fine = new(null, 2, false);

        Assert.IsFalse((await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.StaffScopeFor(Here), Here.Id, fine, Staff)).IsSuccess);
        Assert.IsFalse((await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(other), Here.Id, fine, Staff)).IsSuccess);
        Assert.IsFalse((await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(Here), Here.Id, fine with { GamesPerParty = 0 }, Staff)).IsSuccess);
        Assert.IsFalse((await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(Here), Here.Id, fine with { Words = new string('a', 201) }, Staff)).IsSuccess);
        Assert.IsTrue((await settings.SaveLaserSettingsAsync(SchedulingTestHelpers.ManagerScopeFor(Here), Here.Id, fine, Staff)).IsSuccess);
    }
}
