using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyLaserRulesTests
{
    // A Saturday in winter, so venue time and UTC are the same.
    private static readonly DateTime Noon = new(2027, 1, 16, 12, 0, 0, DateTimeKind.Utc);

    private static PartyBooking Party(Action<PartyBooking>? change = null)
    {
        PartyBooking party = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = 1,
            LocationId = 1,
            StartUtc = Noon,
            EndUtc = Noon.AddHours(2),
            PartyType = "Shoot and Slide"
        };
        change?.Invoke(party);

        return party;
    }

    private static PartyLocationSettings Settings(string? words = null, int gamesPerParty = 2, int? offset = null) =>
        new() { LocationId = 1, LaserPartyWords = words, LaserGamesPerParty = gamesPerParty, LaserTagOffsetMinutes = offset };

    // Games by how many minutes after noon each started.
    private static List<LaserGameTime> Games(params int[] minutes) => [.. minutes.Select(x => new LaserGameTime(Id(x), Noon.AddMinutes(x)))];

    private static Guid Id(int minutes) => new(minutes, 0, 0, new byte[8]);

    private static void Matches(PartyBooking party, PartyLocationSettings? settings, List<LaserGameTime> games, int[] expected, DateTime? marked = null) =>
        CollectionAssert.AreEqual(expected.Select(Id).ToList(), PartyLaserRules.Match(party, settings, marked, games));

    [TestMethod]
    public void Match_TakesTheFirstTwoGamesFromArrival_WhenThereIsNoLaserTime() =>
        Matches(Party(), Settings(), Games(27, 14, 2, -40), [2, 14]);

    [TestMethod]
    public void Match_FollowsThePartysOwnLaserTime_ThenTheLocationsUsualOne()
    {
        List<LaserGameTime> games = Games(2, 14, 46, 58, 75, 87);

        Matches(Party(x => x.LaserTagTimeUtc = Noon.AddMinutes(75)), Settings(offset: 45), games, [75, 87]);
        Matches(Party(), Settings(offset: 45), games, [46, 58]);
        Matches(Party(), null, games, [2, 14]);
    }

    [TestMethod]
    public void Match_TakesAsManyGamesAsTheLocationSays()
    {
        Matches(Party(), Settings(gamesPerParty: 1), Games(2, 14, 26), [2]);
        Matches(Party(), Settings(gamesPerParty: 3), Games(2, 14, 26, 38), [2, 14, 26]);
    }

    [TestMethod]
    public void Match_IgnoresAGameTooFarFromTheLaserTimeOrFromTheOneBefore()
    {
        Matches(Party(), Settings(), Games(-11, 30), []);
        Matches(Party(), Settings(), Games(-10), [-10]);
        Matches(Party(), Settings(), Games(2, 22), [2]);
        Matches(Party(), Settings(), Games(2, 21), [2, 21]);
    }

    [TestMethod]
    public void Match_OnlySuggestsForTypesWithOneOfTheLocationsWords()
    {
        List<LaserGameTime> games = Games(2, 14);

        Matches(Party(), Settings("lazer, SHOOT"), games, [2, 14]);
        Matches(Party(x => x.PartyType = "Play + Inflatable"), Settings("lazer, shoot"), games, []);
        Matches(Party(x => x.PartyType = "Play + Inflatable"), Settings("  ,"), games, [2, 14]);
    }

    [TestMethod]
    public void Match_MovesWithADelay_ButOnlyForTheTimeItWasSetFor()
    {
        List<LaserGameTime> games = Games(2, 14, 41, 53);

        Matches(Party(x => (x.DelayMinutes, x.DelayStartUtc) = (40, x.StartUtc)), Settings(), games, [41, 53]);
        Matches(Party(x => (x.DelayMinutes, x.DelayStartUtc) = (40, x.StartUtc.AddDays(-7))), Settings(), games, [2, 14]);
    }

    [TestMethod]
    public void Match_GoesByWhenStaffMarkedLaserTag_WhichIsOftenALittleLate() =>
        Matches(Party(x => (x.DelayMinutes, x.DelayStartUtc) = (30, x.StartUtc)), Settings(), Games(2, 14, 60, 72), [60, 72], Noon.AddMinutes(75));

    // Marking it says roughly when they started, not that the game before was theirs as well.
    [TestMethod]
    public void Match_NeverReachesFurtherBackBecauseStaffMarkedLaserTag()
    {
        PartyBooking party = Party(x => x.LaserTagTimeUtc = Noon.AddMinutes(30));
        List<LaserGameTime> games = Games(18, 31, 45);

        Matches(party, Settings("shoot"), games, [31, 45], Noon.AddMinutes(32));
        CollectionAssert.AreEqual(new[] { false, true, true },
            new[] { 18, 31, 45 }.Select(x => PartyLaserRules.MayAddAutomatically(party, Settings("shoot"), Noon.AddMinutes(32), games, 0, Id(x))).ToArray());
    }

    [TestMethod]
    public void Match_StartsFromTheGameUnderWay_WhenAPartyIsMarkedEarly()
    {
        PartyBooking party = Party(x => x.LaserTagTimeUtc = Noon.AddMinutes(60));

        Matches(party, Settings(), Games(5, 18, 31, 45), [18, 31], Noon.AddMinutes(20));
        Matches(party, Settings(), Games(-30, 22, 35), [22, 35], Noon.AddMinutes(20));
    }

    // Any of the games before a late mark could be the public's, so only a person may add an earlier one.
    [TestMethod]
    public void MayAddAutomatically_TakesOnlyTheGameUnderWay_WhenAPartyIsMarkedVeryLate()
    {
        PartyBooking party = Party();
        List<LaserGameTime> games = Games(2, 14, 60, 72, 84);

        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(party, Settings("shoot"), Noon.AddMinutes(75), games, 0, Id(60)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(party, Settings("shoot"), Noon.AddMinutes(75), games, 0, Id(72)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(party, Settings("shoot"), Noon.AddMinutes(75), games, 1, Id(84)));
    }

    [TestMethod]
    [DataRow(PrivateHireKind.LaserTagOnly, null)]
    [DataRow(PrivateHireKind.LaserTagAndPlay, null)]
    [DataRow(PrivateHireKind.LaserTagAndPlay, "Party Room 1")]
    public void Match_GivesALaserHireEveryGame(PrivateHireKind kind, string? room)
    {
        int[] all = [.. Enumerable.Range(0, 12).Select(x => x * 10)];

        Matches(Party(x => (x.HireKind, x.Room, x.PartyType) = (kind, room, "")), Settings("shoot", gamesPerParty: 1), Games([.. all, -5, 120]), all);
    }

    [TestMethod]
    public void Match_GivesAPartyWithTheWholeVenueEveryGame()
    {
        int[] all = [.. Enumerable.Range(0, 12).Select(x => x * 10)];
        PartyBooking exclusive = Party(x => (x.PartyType, x.RoomSource) = ("Exclusive hire", PartyRoomSource.WholeVenue));

        Matches(exclusive, Settings("shoot"), Games(all), all);

        // A person gave it one room instead, so it's an ordinary party again.
        exclusive.Room = "Party Room 1";
        Matches(exclusive, Settings("shoot"), Games(all), []);
    }

    [TestMethod]
    public void Match_GivesAPlayOnlyHireNothing_UnlessItHasTheWholeVenue()
    {
        Matches(Party(x => x.HireKind = PrivateHireKind.PlayOnly), Settings(), Games(2, 14), []);
        Matches(Party(x => (x.HireKind, x.RoomSource) = (PrivateHireKind.PlayOnly, PartyRoomSource.WholeVenue)), Settings(), Games(2, 14), [2, 14]);
    }

    [TestMethod]
    public void Match_CarriesOnPastMidnight_AndPastTheEndWhenAHireRunsLate()
    {
        PartyBooking hire = Party(x =>
        {
            x.HireKind = PrivateHireKind.LaserTagOnly;
            x.StartUtc = Noon.AddHours(10);
            x.EndUtc = Noon.AddHours(13);
            (x.DelayMinutes, x.DelayStartUtc) = (30, x.StartUtc);
        });

        Matches(hire, Settings(), Games(590, 605, 710, 730, 779, 805, 811), [605, 710, 730, 779, 805]);
        Assert.IsTrue(PartyLaserRules.Counts(hire, Noon.AddMinutes(805)), "Played after midnight, while the hire was still here.");
    }

    [TestMethod]
    public void Counts_DropsAGame_OncePartyIsMovedToAnotherDay()
    {
        PartyBooking party = Party();

        Assert.IsTrue(PartyLaserRules.Counts(party, Noon.AddMinutes(2)));

        // Moved on the same day, after it had played.
        (party.StartUtc, party.EndUtc) = (Noon.AddHours(4), Noon.AddHours(6));
        Assert.IsTrue(PartyLaserRules.Counts(party, Noon.AddMinutes(2)));

        foreach (int days in new[] { 7, -7 })
        {
            (party.StartUtc, party.EndUtc) = (Noon.AddDays(days), Noon.AddDays(days).AddHours(2));
            Assert.IsFalse(PartyLaserRules.Counts(party, Noon.AddMinutes(2)));
        }
    }

    [TestMethod]
    public void MayAddAutomatically_NeedsWords_UnlessThePartyHasTheArena()
    {
        List<LaserGameTime> games = Games(2, 14);

        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(Party(), Settings(), null, games, 0, Id(2)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, games, 0, Id(2)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(x => x.HireKind = PrivateHireKind.LaserTagOnly), Settings(), null, games, 9, Id(14)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(x => x.RoomSource = PartyRoomSource.WholeVenue), Settings(), null, games, 9, Id(14)));
        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(
            Party(x => (x.HireKind, x.RoomSource) = (PrivateHireKind.PlayOnly, PartyRoomSource.WholeVenue)), Settings("play"), null, games, 0, Id(2)));
    }

    [TestMethod]
    public void MayAddAutomatically_LeavesAGameThatStartedWellBeforeTheParty_AndStillTakesItsOwnTwo()
    {
        List<LaserGameTime> games = Games(-9, 2, 14, 26);

        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, games, 0, Id(-9)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, games, 0, Id(2)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, games, 1, Id(14)));
        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, games, 2, Id(26)));
        Assert.IsTrue(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, Games(-3), 0, Id(-3)));
    }

    [TestMethod]
    public void MayAddAutomatically_StopsAtTheLocationsNumber_WhoeverAddedThem() =>
        Assert.IsFalse(PartyLaserRules.MayAddAutomatically(Party(), Settings("shoot"), null, Games(2, 14), 2, Id(14)));
}
