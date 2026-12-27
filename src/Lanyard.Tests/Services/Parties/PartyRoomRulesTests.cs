using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyRoomRulesTests
{
    private const string One = "Party Room 1";
    private const string Two = "Party Room 2";
    private const string Three = "Party Room 3";
    private const string Laser = "Play and Laser Party";
    private const string Play = "Play Party";

    // Winter, so UTC is the venue's own time.
    private static readonly DateOnly Day = new(2027, 2, 13);
    private static readonly DateTime Now = new(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly PartyRoomRule Rule = new(PartyRoomRules.ParseWords(PartyRoomRules.DefaultWords), Two, [One, Two], null);

    private static DateTime At(string time) => Day.ToDateTime(TimeOnly.Parse(time), DateTimeKind.Utc);

    private static PartyBooking Party(string type, string start, string end, string? room = null, PartyRoomSource source = PartyRoomSource.NotChosen,
        PrivateHireKind? hire = null, int bookedDay = 1) => new()
        {
            Id = Guid.NewGuid(),
            CompanyId = 1,
            LocationId = 1,
            PartyType = type,
            HireKind = hire,
            StartUtc = At(start),
            EndUtc = At(end),
            Room = room,
            RoomSource = source,
            CreateDate = new DateTime(2027, 1, bookedDay, 12, 0, 0, DateTimeKind.Utc)
        };

    private static PartyBooking Auto(string type, string start, string end, string room) => Party(type, start, end, room, PartyRoomSource.Automatic);

    private static Dictionary<Guid, string?> Plan(PartyBooking[] parties, PartyBooking[]? moved = null, PartyRoomRule? rule = null, DateTime? now = null, bool startAgain = false) =>
        PartyRoomRules.Plan(rule ?? Rule, parties, new HashSet<DateOnly> { Day }, (moved ?? []).Select(x => x.Id).ToHashSet(), now ?? Now, startAgain);

    // Where a party ends up: its planned room, or the one it has if the plan leaves it alone.
    private static string? RoomOf(PartyBooking party, Dictionary<Guid, string?> plan) => plan.TryGetValue(party.Id, out string? room) ? room : party.Room;

    [TestMethod]
    [DataRow("Play and Laser Party", true)]
    [DataRow("1 Hour Lazer Tag Private Hire & Soft play", true)]
    [DataRow("Play, Inflatable & LASER tag Exclusive Hire 6.30pm-8.30pm", true)]
    [DataRow("1 Hour Shoot & Slide Private hire", true)]
    [DataRow("Play Party.", false)]
    [DataRow("Play & Inflatable Exclusive Hire 6.30pm - 8.30pm", false)]
    [DataRow("", false)]
    public void IsLaser_GoesByTheWordsInTheType(string type, bool laser) =>
        Assert.AreEqual(laser, PartyRoomRules.IsLaser(Party(type, "10:30", "12:30"), Rule.Words));

    [TestMethod]
    public void IsLaser_IncludesALaserHireWhateverTheWordsSay()
    {
        Assert.IsTrue(PartyRoomRules.IsLaser(Party("", "10:30", "12:30", hire: PrivateHireKind.LaserTagOnly), []));
        Assert.IsFalse(PartyRoomRules.IsLaser(Party("", "10:30", "12:30", hire: PrivateHireKind.PlayOnly), Rule.Words));
    }

    [TestMethod]
    public void ParseWords_DropsBlanksAndRepeats() =>
        CollectionAssert.AreEqual(new[] { "laser", "shoot" }, PartyRoomRules.ParseWords(" laser, ,Laser,  shoot ,").ToArray());

    [TestMethod]
    public void Plan_LaserGoesInTheLaserRoomAndOthersInAnother()
    {
        PartyBooking laser = Party(Laser, "10:30", "12:30");
        PartyBooking play = Party(Play, "10:30", "12:30");

        Dictionary<Guid, string?> plan = Plan([play, laser]);

        Assert.AreEqual(Two, plan[laser.Id]);
        Assert.AreEqual(One, plan[play.Id]);
    }

    [TestMethod]
    public void Plan_WithoutLaserIsNeverPutInTheLaserRoom()
    {
        PartyBooking first = Party(Play, "10:30", "12:30");
        PartyBooking second = Party(Play, "11:30", "13:30");

        Dictionary<Guid, string?> plan = Plan([first, second]);

        Assert.AreEqual(One, plan[first.Id]);
        Assert.IsNull(plan[second.Id]);
    }

    [TestMethod]
    public void Plan_SecondOfTwoLaserPartiesGoesInTheNextFreeRoom()
    {
        PartyBooking first = Party(Laser, "10:30", "12:30");
        PartyBooking second = Party(Laser, "11:30", "13:30");
        PartyBooking third = Party(Laser, "11:30", "13:30", bookedDay: 2);

        Dictionary<Guid, string?> plan = Plan([third, second, first]);

        Assert.AreEqual(Two, plan[first.Id]);
        Assert.AreEqual(One, plan[second.Id]);
        Assert.IsNull(plan[third.Id], "nothing is free");
    }

    [TestMethod]
    public void Plan_TriesTheOtherRoomsInTheirOrder()
    {
        PartyBooking a = Party(Play, "10:30", "12:30");
        PartyBooking b = Party(Play, "10:30", "12:30", bookedDay: 2);

        Dictionary<Guid, string?> plan = Plan([a, b], rule: Rule with { Rooms = [Three, Two, One] });

        Assert.AreEqual(Three, plan[a.Id]);
        Assert.AreEqual(One, plan[b.Id]);
    }

    [TestMethod]
    [DataRow("12:50", Two)]
    [DataRow("12:49", One)]
    public void Plan_NeedsTwentyMinutesBetweenParties(string start, string expected)
    {
        PartyBooking first = Party(Laser, "10:30", "12:30");
        PartyBooking second = Party(Laser, start, "15:00");

        Assert.AreEqual(expected, Plan([first, second])[second.Id]);
    }

    [TestMethod]
    public void Plan_NeverTouchesAPersonsChoiceAndWorksRoundIt()
    {
        PartyBooking chosen = Party(Play, "10:30", "12:30", " party room  2 ", PartyRoomSource.Person);
        PartyBooking noRoom = Party(Laser, "15:00", "17:00", null, PartyRoomSource.Person);
        PartyBooking laser = Auto(Laser, "11:30", "13:30", Two);

        Dictionary<Guid, string?> plan = Plan([chosen, noRoom, laser]);

        Assert.IsFalse(plan.ContainsKey(chosen.Id));
        Assert.IsFalse(plan.ContainsKey(noRoom.Id));
        Assert.AreEqual(One, plan[laser.Id]);
    }

    [TestMethod]
    public void Plan_ThePartyInTheRoomKeepsItWhenALaterBookingOverlaps()
    {
        PartyBooking there = Auto(Laser, "11:30", "13:30", Two);
        PartyBooking added = Party(Laser, "10:30", "12:30");

        Dictionary<Guid, string?> plan = Plan([there, added], moved: [added]);

        Assert.AreEqual(Two, RoomOf(there, plan));
        Assert.AreEqual(One, plan[added.Id]);
    }

    [TestMethod]
    public void Plan_APartyMovedIntoAClashGivesWay()
    {
        PartyBooking stayed = Auto(Laser, "11:30", "13:30", Two);
        PartyBooking moved = Auto(Laser, "10:30", "12:30", Two);

        Dictionary<Guid, string?> plan = Plan([stayed, moved], moved: [moved]);

        Assert.AreEqual(Two, RoomOf(stayed, plan));
        Assert.AreEqual(One, plan[moved.Id]);
    }

    [TestMethod]
    public void Plan_APartyWithoutLaserKeepsItsRoomWhenALaserPartyOverflows()
    {
        PartyBooking play = Auto(Play, "11:30", "13:30", One);
        PartyBooking laser = Auto(Laser, "11:30", "13:30", Two);
        PartyBooking added = Party(Laser, "11:30", "13:30");

        Dictionary<Guid, string?> plan = Plan([play, laser, added], moved: [added]);

        Assert.AreEqual(One, RoomOf(play, plan));
        Assert.IsNull(plan[added.Id]);
    }

    [TestMethod]
    public void Plan_WhenTheClashGoesALaserPartyMovesBackAndFreesTheRoom()
    {
        PartyBooking overflowed = Auto(Laser, "11:30", "13:30", One);
        PartyBooking waiting = Party(Play, "11:30", "13:30");
        PartyBooking cancelled = Auto(Laser, "10:30", "12:30", Two);
        cancelled.Status = PartyBookingStatus.Cancelled;

        Dictionary<Guid, string?> plan = Plan([overflowed, waiting, cancelled]);

        Assert.AreEqual(Two, plan[overflowed.Id]);
        Assert.AreEqual(One, plan[waiting.Id]);
        Assert.IsFalse(plan.ContainsKey(cancelled.Id));
    }

    [TestMethod]
    public void Plan_APartyThatStopsBeingLaserLeavesTheLaserRoom()
    {
        PartyBooking party = Auto(Play, "10:30", "12:30", Two);

        Assert.AreEqual(One, Plan([party])[party.Id]);
    }

    [TestMethod]
    public void Plan_AWholeVenueHireTakesEveryRoomAndGetsNone()
    {
        PartyBooking hire = Party("", "18:30", "20:30", hire: PrivateHireKind.LaserTagAndPlay);
        PartyBooking laser = Party(Laser, "18:00", "19:00");
        PartyBooking turnedIntoOne = Auto("", "10:30", "12:30", Two);
        turnedIntoOne.HireKind = PrivateHireKind.LaserTagAndPlay;

        Dictionary<Guid, string?> plan = Plan([hire, laser, turnedIntoOne]);

        Assert.IsFalse(plan.TryGetValue(hire.Id, out string? room) && room is not null);
        Assert.IsNull(plan[laser.Id]);
        Assert.IsNull(plan[turnedIntoOne.Id]);
    }

    [TestMethod]
    public void Plan_OnTheDay_FillsABlankButNeverMovesOrClears()
    {
        PartyBooking wrongRoom = Auto(Play, "11:30", "13:30", Two);
        PartyBooking blank = Party(Laser, "15:00", "17:00");
        PartyBooking started = Party(Laser, "09:00", "10:00");

        Dictionary<Guid, string?> plan = Plan([wrongRoom, blank, started], now: At("09:30"));

        Assert.IsFalse(plan.ContainsKey(wrongRoom.Id));
        Assert.AreEqual(Two, plan[blank.Id]);
        Assert.IsFalse(plan.ContainsKey(started.Id));
    }

    [TestMethod]
    public void Plan_CountsAPartyRunningLateUntilItsNewFinish()
    {
        PartyBooking late = Auto(Laser, "10:30", "12:30", Two);
        late.DelayMinutes = 30;
        late.DelayStartUtc = late.StartUtc;
        PartyBooking next = Party(Laser, "13:00", "15:00");

        Assert.AreEqual(One, Plan([late, next], now: At("10:00"))[next.Id]);
    }

    [TestMethod]
    public void Plan_OnTheDay_APartyMovedOrReinstatedGivesWayToTheOneInTheRoom()
    {
        PartyBooking there = Auto(Play, "15:00", "17:00", One);
        PartyBooking reinstated = Auto(Play, "15:00", "17:00", One);

        Dictionary<Guid, string?> plan = Plan([there, reinstated], moved: [reinstated], now: At("09:30"));

        Assert.AreEqual(One, RoomOf(there, plan));
        Assert.IsNull(RoomOf(reinstated, plan));
    }

    [TestMethod]
    public void Plan_OnTheDay_APartyMovedKeepsItsRoomWhileItsFree()
    {
        PartyBooking laser = Auto(Laser, "15:00", "17:00", One);

        Assert.AreEqual(One, RoomOf(laser, Plan([laser], moved: [laser], now: At("09:30"))));
    }

    [TestMethod]
    public void Plan_OnTheDay_APartyChangedToAWholeVenueHireTakesEveryRoom()
    {
        PartyBooking hire = Auto("", "15:00", "17:00", Two);
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;
        PartyBooking play = Party(Play, "15:00", "17:00");

        Dictionary<Guid, string?> plan = Plan([hire, play], now: At("09:30"));

        Assert.IsNull(RoomOf(hire, plan));
        Assert.IsNull(plan[play.Id]);
        Assert.IsNull(Plan([hire, play], now: At("15:00").AddMinutes(-1))[play.Id]);
    }

    [TestMethod]
    public void Plan_AWholeVenueHireThatHasStartedStillTakesEveryRoom()
    {
        PartyBooking hire = Auto("", "09:00", "17:00", Two);
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;
        PartyBooking play = Party(Play, "15:00", "17:00");

        Assert.IsNull(Plan([hire, play], now: At("09:30"))[play.Id]);
    }

    [TestMethod]
    public void Plan_LeavesARoomThatHasBeenRemoved()
    {
        PartyBooking play = Auto(Play, "15:00", "17:00", Three);

        Assert.AreEqual(One, Plan([play])[play.Id]);
    }

    [TestMethod]
    public void Plan_APartyRunningLateNeedsTheRoomUntilItsNewFinish()
    {
        PartyBooking late = Party(Play, "12:00", "14:00");
        late.DelayMinutes = 90;
        late.DelayStartUtc = late.StartUtc;
        PartyBooking next = Party(Play, "15:00", "17:00", One, PartyRoomSource.Person);

        Assert.IsNull(Plan([late, next], now: At("10:00"))[late.Id]);
    }

    [TestMethod]
    public void Plan_ForNewBookingsOnly_LeavesOlderPartiesAlone()
    {
        PartyBooking older = Party(Laser, "10:30", "12:30", bookedDay: 3);
        PartyBooking newer = Party(Laser, "15:00", "17:00", bookedDay: 5);
        PartyBooking placedBefore = Auto(Play, "15:00", "17:00", Two);
        PartyRoomRule rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        // Even when the older party's own time has just changed.
        Dictionary<Guid, string?> plan = Plan([older, newer, placedBefore], moved: [older], rule: rule);

        Assert.IsFalse(plan.ContainsKey(older.Id));
        Assert.AreEqual(Two, plan[newer.Id]);
        Assert.AreEqual(One, plan[placedBefore.Id], "one it has already placed is still its to look after");
    }

    [TestMethod]
    public void Plan_StartingAgainIgnoresWhereItPutThemBefore()
    {
        PartyBooking early = Auto(Laser, "10:30", "12:30", One);
        PartyBooking late = Auto(Laser, "11:30", "13:30", Two);

        Dictionary<Guid, string?> plan = Plan([early, late], startAgain: true);

        Assert.AreEqual(Two, plan[early.Id]);
        Assert.AreEqual(One, plan[late.Id]);
    }

    [TestMethod]
    public void Plan_OnlyPlansTheDaysAsked()
    {
        PartyBooking other = Party(Laser, "10:30", "12:30");
        other.StartUtc = other.StartUtc.AddDays(1);
        other.EndUtc = other.EndUtc.AddDays(1);

        Assert.AreEqual(0, Plan([other]).Count);
    }
}
