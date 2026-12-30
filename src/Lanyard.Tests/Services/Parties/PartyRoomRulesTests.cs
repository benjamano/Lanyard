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
    private const string WholeVenue = "the whole venue";
    private const string Laser = "Play and Laser Party";
    private const string Play = "Play Party";

    // Winter, so UTC is the venue's own time.
    private static readonly DateOnly Day = new(2027, 2, 13);
    private static readonly DateTime Now = new(2027, 2, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly PartyRoomPick WholeVenueRule = new(["shoot"], false, false, WholeVenue: true, []);
    private static readonly PartyRoomPick LaserRule = new(["laser", "lazer"], false, false, false, [Two, One]);
    private static readonly PartyRoomPick OthersRule = new([], false, AllOthers: true, false, [One]);
    private static readonly PartyRoomSetup Rule = new([WholeVenueRule, LaserRule, OthersRule], [One, Two], 20, null);

    // Others may use the laser room too, when it's free.
    private static readonly PartyRoomSetup Shared = Rule with { Rules = [WholeVenueRule, LaserRule, OthersRule with { Rooms = [One, Two] }] };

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

    private static Dictionary<Guid, string?> Plan(PartyBooking[] parties, PartyBooking[]? moved = null, PartyRoomSetup? rule = null, DateTime? now = null, PartyBooking[]? retyped = null) =>
        Places(parties, moved, rule, now, retyped).ToDictionary(x => x.Key, x => x.Value.WholeVenue ? WholeVenue : x.Value.Room);

    private static Dictionary<Guid, PartyPlace> Places(PartyBooking[] parties, PartyBooking[]? moved, PartyRoomSetup? rule, DateTime? now, PartyBooking[]? retyped) =>
        PartyRoomRules.Plan(rule ?? Rule, parties, new HashSet<DateOnly> { Day }, (moved ?? []).Select(x => x.Id).ToHashSet(),
            (retyped ?? []).Select(x => x.Id).ToHashSet(), now ?? Now);

    // Where a party ends up: its planned room, or the one it has if the plan leaves it alone.
    private static string? RoomOf(PartyBooking party, Dictionary<Guid, string?> plan) => plan.TryGetValue(party.Id, out string? room) ? room : party.Room;

    [TestMethod]
    [DataRow("Play and Laser Party", null, "laser")]
    [DataRow("1 Hour Lazer Tag Private Hire & Soft play", null, "laser")]
    [DataRow("Play, Inflatable & LASER tag party", null, "laser")]
    [DataRow("1 Hour Shoot & Slide", null, "shoot")]
    [DataRow("Shoot and laser", null, "shoot")]
    [DataRow("Play Party.", null, "others")]
    [DataRow("", null, "others")]
    [DataRow("", PrivateHireKind.LaserTagOnly, "laser")]
    [DataRow("", PrivateHireKind.PlayOnly, "others")]
    public void RuleFor_IsTheFirstWhoseWordsAreInTheTypeOrTheHire(string type, PrivateHireKind? hire, string expected)
    {
        PartyRoomPick others = OthersRule with { };
        PartyRoomPick[] rules = [WholeVenueRule, LaserRule, others];
        PartyRoomPick wanted = expected switch { "shoot" => WholeVenueRule, "laser" => LaserRule, _ => others };

        Assert.AreSame(wanted, PartyRoomRules.RuleFor(Party(type, "10:30", "12:30", hire: hire), rules));
    }

    [TestMethod]
    public void RuleFor_AnyPrivateHireNeedsNoWords()
    {
        PartyRoomPick hires = new([], AnyPrivateHire: true, AllOthers: false, WholeVenue: true, []);

        Assert.AreSame(hires, PartyRoomRules.RuleFor(Party("", "10:30", "12:30", hire: PrivateHireKind.PlayOnly), [hires, OthersRule]));
        Assert.AreSame(OthersRule, PartyRoomRules.RuleFor(Party("Private hire", "10:30", "12:30"), [hires, OthersRule]));
        Assert.IsNull(PartyRoomRules.RuleFor(Party(Play, "10:30", "12:30"), [hires]));
    }

    [TestMethod]
    public void Setup_OrdersTheRulesAndSkipsRemovedRooms()
    {
        PartyRoom one = new() { Id = Guid.NewGuid(), LocationId = 1, Name = One };
        PartyRoom two = new() { Id = Guid.NewGuid(), LocationId = 1, Name = Two };
        PartyRoomRule Row(int order, string? words, bool others, params Guid[] rooms) =>
            new() { CompanyId = 1, LocationId = 1, SortOrder = order, Words = words, AllOthers = others, RoomIds = [.. rooms] };

        PartyRoomSetup setup = PartyRoomRules.Setup(new PartyLocationSettings { LocationId = 1, AutoRoomClearMinutes = 15 },
            [Row(0, null, true, one.Id), Row(2, "disco", false, two.Id), Row(1, "laser", false, Guid.NewGuid(), two.Id, one.Id)], [one, two]);

        CollectionAssert.AreEqual(new[] { "laser", "disco", null }, setup.Rules.Select(x => x.Words.FirstOrDefault()).ToArray());
        CollectionAssert.AreEqual(new[] { Two, One }, setup.Rules[0].Rooms.ToArray());
        Assert.AreEqual(15, setup.ClearMinutes);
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

        Dictionary<Guid, string?> plan = Plan([a, b], rule: Rule with { Rooms = [Three, Two, One], Rules = [LaserRule, OthersRule with { Rooms = [Three, One] }] });

        Assert.AreEqual(Three, plan[a.Id]);
        Assert.AreEqual(One, plan[b.Id]);
    }

    [TestMethod]
    [DataRow("12:50", Two)]
    [DataRow("12:49", One)]
    public void Plan_NeedsTheTimeToClearTheRoomBetweenParties(string start, string expected)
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

        Assert.AreEqual(WholeVenue, plan[hire.Id]);
        Assert.IsNull(plan[laser.Id]);
        Assert.AreEqual(WholeVenue, plan[turnedIntoOne.Id]);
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

        Assert.AreEqual(WholeVenue, RoomOf(hire, plan));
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
        PartyRoomSetup rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        // Even when the older party's own time has just changed.
        Dictionary<Guid, string?> plan = Plan([older, newer, placedBefore], moved: [older], rule: rule);

        Assert.IsFalse(plan.ContainsKey(older.Id));
        Assert.AreEqual(Two, plan[newer.Id]);
        Assert.AreEqual(One, RoomOf(placedBefore, plan), "the laser rule still comes first, so it makes way");
    }

    [TestMethod]
    public void Plan_ForNewBookingsOnly_OnePlacedBeforeStaysUntilItsTypeChanges()
    {
        PartyBooking party = Auto(Play, "10:30", "12:30", Two);
        PartyBooking toHire = Auto("Shoot", "15:00", "17:00", Two);
        PartyBooking wasHire = Party(Play, "18:00", "20:00", source: PartyRoomSource.WholeVenue);
        PartyRoomSetup rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        Dictionary<Guid, string?> kept = Plan([party, toHire, wasHire], rule: rule);
        Dictionary<Guid, string?> changed = Plan([party, toHire, wasHire], rule: rule, retyped: [party, toHire, wasHire]);

        Assert.AreEqual(Two, kept[party.Id]);
        Assert.AreEqual(Two, kept[toHire.Id]);
        Assert.AreEqual(WholeVenue, kept[wasHire.Id]);
        Assert.AreEqual(One, changed[party.Id]);
        Assert.AreEqual(WholeVenue, changed[toHire.Id]);
        Assert.AreEqual(One, changed[wasHire.Id]);
    }

    [TestMethod]
    public void Plan_ForNewBookingsOnly_OnePlacedBeforeKeepsItsRoomWhenItMoves_WhileItsFree()
    {
        PartyBooking party = Auto(Play, "10:45", "12:45", Two);
        PartyBooking laser = Auto(Laser, "11:00", "13:00", Two);
        PartyRoomSetup rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        Assert.AreEqual(Two, Plan([party], moved: [party], rule: rule)[party.Id]);
        Assert.AreEqual(One, Plan([party, laser], moved: [party], rule: rule)[party.Id]);
    }

    [TestMethod]
    public void Plan_ALaserTagAndPlayHireTakesEveryRoom_WithNoRuleForIt()
    {
        PartyBooking hire = Auto("", "10:30", "12:30", Two);
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;

        Assert.AreEqual(WholeVenue, Plan([hire], rule: Rule with { Rules = [WholeVenueRule] })[hire.Id]);
    }

    [TestMethod]
    public void Plan_AWholeVenueRuleTakesEveryRoom_ButNotFromAPartyAlreadyInOne()
    {
        PartyBooking hire = Party("Shoot & Slide", "11:00", "12:00");
        PartyBooking there = Auto(Play, "10:30", "12:30", One);
        PartyBooking blank = Party(Laser, "10:30", "12:30");
        PartyBooking later = Party(Laser, "12:20", "14:00");

        Dictionary<Guid, string?> plan = Plan([hire, there, blank, later]);

        Assert.AreEqual(WholeVenue, plan[hire.Id]);
        Assert.AreEqual(One, plan[there.Id], "the diary shows the clash");
        Assert.IsNull(plan[blank.Id]);
        Assert.AreEqual(Two, plan[later.Id]);
    }

    [TestMethod]
    [DataRow(One, PartyRoomSource.Person)]
    [DataRow(null, PartyRoomSource.Person)]
    [DataRow(One, PartyRoomSource.NotChosen)]
    public void Plan_AWholeVenueRuleComesBeforeAPersonsRoom(string? room, PartyRoomSource source)
    {
        PartyBooking byRule = Party("Shoot & Slide", "10:30", "12:30", room, source);
        PartyBooking hire = Party("", "14:30", "16:30", room, source, PrivateHireKind.LaserTagAndPlay);
        PartyBooking laser = Party(Laser, "10:30", "12:30");

        Dictionary<Guid, string?> plan = Plan([byRule, hire, laser]);

        Assert.AreEqual(WholeVenue, plan[byRule.Id]);
        Assert.AreEqual(WholeVenue, plan[hire.Id]);
        Assert.AreEqual(WholeVenue, Plan([hire], rule: Rule with { Rules = [WholeVenueRule] })[hire.Id], "with no rule for it");
        Assert.IsNull(plan[laser.Id]);
        Assert.IsFalse(Plan([byRule], now: At("09:30")).ContainsKey(byRule.Id), "no party changes room on the day");
        Assert.AreEqual(WholeVenue, Plan([byRule], moved: [byRule], now: At("09:30"))[byRule.Id], "unless it's booked or moved then");
        Assert.IsFalse(Plan([byRule], moved: [byRule], now: At("11:00")).ContainsKey(byRule.Id), "and never once it has started");
    }

    [TestMethod]
    [DataRow(false, 1, "16:30", false)]
    [DataRow(false, 1, "17:00", true)]
    [DataRow(false, 2, "16:30", true)]
    [DataRow(true, 1, "17:00", false)]
    public void WillTakeWholeVenue_OnTheDay_OnlyOnceThePartyIsMoved_AsThePlanDoes(bool older, int locationId, string end, bool expected)
    {
        PartyBooking saved = Party("Shoot & Slide", "14:30", "16:30", One, PartyRoomSource.Person, bookedDay: older ? 3 : 5);
        PartyRoomSetup rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        Assert.AreEqual(expected, PartyRoomRules.WillTakeWholeVenue(" Shoot & Slide ", null, locationId, saved.StartUtc, At(end), saved, rule, At("09:30")));

        PartyBooking changed = Party("Shoot & Slide", "14:30", end, One, PartyRoomSource.Person, bookedDay: older ? 3 : 5);
        bool moved = end != "16:30" || locationId != 1;
        Assert.AreEqual(expected, RoomOf(changed, Plan([changed], moved: moved ? [changed] : [], rule: rule, now: At("09:30"))) == WholeVenue);
    }

    [TestMethod]
    public void Plan_AHireWhoseRuleGivesItARoomKeepsTheOneAPersonChose()
    {
        PartyBooking hire = Party("", "10:30", "12:30", One, PartyRoomSource.Person, PrivateHireKind.LaserTagOnly);

        Assert.AreEqual(One, RoomOf(hire, Plan([hire])));
    }

    [TestMethod]
    public void Plan_ForNewBookingsOnly_AnOlderHireKeepsAPersonsRoomUntilItsTypeChanges()
    {
        PartyBooking older = Party("Shoot & Slide", "10:30", "12:30", One, PartyRoomSource.Person, bookedDay: 3);
        PartyBooking newer = Party("Shoot & Slide", "15:00", "17:00", One, PartyRoomSource.Person, bookedDay: 5);
        PartyRoomSetup rule = Rule with { SinceUtc = new DateTime(2027, 1, 4, 0, 0, 0, DateTimeKind.Utc) };

        Dictionary<Guid, string?> plan = Plan([older, newer], moved: [older], rule: rule);

        Assert.AreEqual(One, RoomOf(older, plan));
        Assert.AreEqual(WholeVenue, plan[newer.Id]);
        Assert.AreEqual(WholeVenue, Plan([older], rule: rule, retyped: [older])[older.Id]);
    }

    [TestMethod]
    public void Plan_AHigherRuleGetsItsFirstChoiceFromALowerRulesParty()
    {
        PartyBooking one = Auto(Play, "10:30", "12:30", One);
        PartyBooking two = Auto(Play, "10:30", "12:30", Two);
        PartyBooking laser = Party(Laser, "10:30", "12:30");

        Assert.AreEqual(Two, Plan([one, two], rule: Shared)[two.Id]);

        Dictionary<Guid, string?> plan = Plan([one, two, laser], rule: Shared);

        Assert.AreEqual(Two, plan[laser.Id]);
        Assert.AreEqual(One, plan[one.Id]);
        Assert.IsNull(plan[two.Id]);
        Assert.IsFalse(Plan([one, two, laser], rule: Shared, now: At("09:30")).ContainsKey(two.Id), "never on the day");
    }

    [TestMethod]
    public void Plan_AHigherRulesPartyKeepsItsLaterChoiceWhenALowerRuleWantsIt()
    {
        PartyBooking first = Auto(Laser, "10:30", "12:30", Two);
        PartyBooking overflowed = Auto(Laser, "10:30", "12:30", One);
        PartyBooking play = Party(Play, "10:30", "12:30");

        Dictionary<Guid, string?> plan = Plan([play, first, overflowed], rule: Shared);

        Assert.AreEqual(One, plan[overflowed.Id]);
        Assert.IsNull(plan[play.Id]);
    }

    [TestMethod]
    [DataRow("12:30", Two)]
    [DataRow("12:20", One)]
    public void Plan_APartyWithPartOfItsTimeInTheRoomOnlyNeedsItThen(string start, string expected)
    {
        PartyRoomSetup rule = Rule with { Rules = [LaserRule with { FromMinutes = 25 }, OthersRule], ClearMinutes = 25 };
        PartyBooking first = Party(Laser, "10:30", "12:30");
        PartyBooking second = Party(Laser, start, "15:00");

        Assert.AreEqual(expected, Plan([first, second], rule: rule)[second.Id]);
    }

    [TestMethod]
    public void Plan_ASetLengthFreesTheRoomEarly_AndOneThatWouldBeEmptyIsTheWholeParty()
    {
        PartyBooking first = Party(Laser, "10:30", "12:30");
        PartyBooking second = Party(Laser, "11:30", "13:30");
        PartyRoomSetup shorter = Rule with { Rules = [LaserRule with { ForMinutes = 40 }] };
        PartyRoomSetup empty = Rule with { Rules = [LaserRule with { FromMinutes = 180, ForMinutes = 10 }] };

        Assert.AreEqual(Two, Plan([first, second], rule: shorter)[second.Id]);
        Assert.AreEqual(One, Plan([first, second], rule: empty)[second.Id]);
    }

    [TestMethod]
    public void Plan_WithNoRuleForAPartyLeavesItAlone()
    {
        PartyBooking play = Auto(Play, "10:30", "12:30", Two);
        PartyBooking laser = Party(Laser, "10:30", "12:30");

        Dictionary<Guid, string?> plan = Plan([play, laser], rule: Rule with { Rules = [LaserRule] });

        Assert.IsFalse(plan.ContainsKey(play.Id));
        Assert.AreEqual(One, plan[laser.Id]);
    }

    [TestMethod]
    public void Plan_OnlyPlansTheDaysAsked()
    {
        PartyBooking other = Party(Laser, "10:30", "12:30");
        other.StartUtc = other.StartUtc.AddDays(1);
        other.EndUtc = other.EndUtc.AddDays(1);

        Assert.AreEqual(0, Plan([other]).Count);
    }

    // Room 1 takes 20 children and Room 2 takes 45; every rule may use both.
    private static readonly PartyRoomSetup Sized = Shared with { Holds = new Dictionary<string, int> { [One] = 20, [Two] = 45 } };

    private static PartyBooking Of(int children, PartyBooking party)
    {
        party.ExpectedChildren = children;

        return party;
    }

    [TestMethod]
    [DataRow(20, One)]
    [DataRow(21, Two)]
    [DataRow(45, Two)]
    [DataRow(46, null)]
    [DataRow(0, One)]
    public void Plan_NeverPutsAPartyInARoomTooSmallForIt(int children, string? expected)
    {
        PartyBooking party = Of(children, Party(Play, "10:30", "12:30"));

        Assert.AreEqual(expected, Plan([party], rule: Sized)[party.Id]);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Plan_APartyThatOnlyFitsOneRoomGetsItBeforeASmallerLaserParty(bool laserIsInIt)
    {
        PartyBooking laser = Of(10, laserIsInIt ? Auto(Laser, "10:30", "12:30", Two) : Party(Laser, "10:30", "12:30"));
        PartyBooking play = Of(30, Party(Play, "11:00", "13:00"));

        Dictionary<Guid, string?> plan = Plan([laser, play], rule: Sized);

        Assert.AreEqual(Two, plan[play.Id]);
        Assert.AreEqual(One, plan[laser.Id]);
    }

    [TestMethod]
    public void Plan_WhenBothOnlyFitTheSameRoom_TheHigherRuleGetsIt()
    {
        PartyBooking play = Of(40, Auto(Play, "10:30", "12:30", Two));
        PartyBooking laser = Of(30, Party(Laser, "11:00", "13:00"));

        Dictionary<Guid, string?> plan = Plan([play, laser], rule: Sized);

        Assert.AreEqual(Two, plan[laser.Id]);
        Assert.IsNull(plan[play.Id]);
    }

    [TestMethod]
    public void Plan_AHigherRulesOnlyRoomIsntGivenToABiggerPartyUnderALowerOne()
    {
        PartyBooking laser = Auto(Laser, "11:00", "13:00", Two);
        laser.ExpectedChildren = 10;
        PartyBooking big = Party(Play, "11:00", "13:00", bookedDay: 2);
        big.ExpectedChildren = 30;

        Dictionary<Guid, string?> plan = Plan([laser, big], rule: Sized with { Rules = [LaserRule with { Rooms = [Two] }, OthersRule with { Rooms = [One, Two] }] });

        Assert.AreEqual(Two, RoomOf(laser, plan));
        Assert.IsNull(RoomOf(big, plan));
    }

    [TestMethod]
    public void Plan_ASizeOnARoomNoRuleUsesChangesNothing()
    {
        PartyBooking small = Auto(Laser, "11:00", "13:00", Two);
        small.ExpectedChildren = 10;
        PartyBooking big = Auto(Laser, "11:00", "13:00", One);
        big.ExpectedChildren = 18;

        Dictionary<Guid, string?> plan = Plan([small, big], rule: Shared with { Rooms = [One, Two, Three], Holds = new Dictionary<string, int> { [Three] = 8 } });

        Assert.AreEqual(Two, RoomOf(small, plan));
        Assert.AreEqual(One, RoomOf(big, plan));
    }

    [TestMethod]
    public void Setup_TwoRoomsWithOneName_DontStopItWorking()
    {
        PartyRoom Room(int holds) => new() { Id = Guid.NewGuid(), LocationId = 1, Name = One, MaxChildren = holds };

        Assert.AreEqual(20, PartyRoomRules.Holds([Room(20), Room(30)])[One]);
    }

    [TestMethod]
    public void Plan_WhenBothFitEitherRoom_LaserStillGetsItsFirstChoice()
    {
        PartyBooking play = Of(18, Auto(Play, "10:30", "12:30", Two));
        PartyBooking laser = Of(10, Party(Laser, "11:00", "13:00"));

        Dictionary<Guid, string?> plan = Plan([play, laser], rule: Sized);

        Assert.AreEqual(Two, plan[laser.Id]);
        Assert.AreEqual(One, plan[play.Id]);
    }

    [TestMethod]
    [DataRow(12, 18, false)]
    [DataRow(18, 12, true)]
    [DataRow(15, 15, true)]
    [DataRow(0, 5, false)]
    public void Plan_UnderTheSameRuleTheMostChildrenGetTheRoom(int already, int later, bool keeps)
    {
        PartyBooking first = Of(already, Auto(Laser, "10:30", "12:30", Two));
        PartyBooking second = Of(later, Party(Laser, "11:00", "13:00", bookedDay: 2));

        Dictionary<Guid, string?> plan = Plan([first, second], moved: [second], rule: Sized);

        Assert.AreEqual(keeps ? Two : One, plan[first.Id]);
        Assert.AreEqual(keeps ? One : Two, plan[second.Id]);
    }

    [TestMethod]
    public void Plan_WithNoRoomSizes_TheMostChildrenDontComeFirst()
    {
        PartyBooking first = Of(5, Auto(Laser, "10:30", "12:30", Two));
        PartyBooking second = Of(40, Party(Laser, "11:00", "13:00"));

        Assert.AreEqual(Two, Plan([first, second], rule: Shared)[first.Id]);
    }

    [TestMethod]
    public void Plan_NeverGoesOutsideTheRulesRoomsForABiggerOne()
    {
        PartyBooking play = Of(30, Party(Play, "10:30", "12:30"));

        Assert.IsNull(Plan([play], rule: Sized with { Rules = Rule.Rules })[play.Id]);
    }

    [TestMethod]
    public void Plan_APartyThatOutgrowsItsRoomMoves_ButNotOnTheDay()
    {
        PartyBooking play = Of(30, Auto(Play, "10:30", "12:30", One));

        Assert.AreEqual(Two, Plan([play], rule: Sized)[play.Id]);
        Assert.AreEqual(One, RoomOf(play, Plan([play], rule: Sized, now: At("08:00"))));
        Assert.AreEqual(One, RoomOf(play, Plan([play], moved: [play], rule: Sized, now: At("08:00"))));
    }

    [TestMethod]
    public void Plan_OnTheDay_ABiggerPartyTakesNobodysRoom()
    {
        PartyBooking small = Of(10, Auto(Laser, "10:30", "12:30", Two));
        PartyBooking big = Of(30, Party(Laser, "11:00", "13:00"));

        Dictionary<Guid, string?> plan = Plan([small, big], moved: [big], rule: Sized, now: At("08:00"));

        Assert.AreEqual(Two, RoomOf(small, plan));
        Assert.IsNull(plan[big.Id]);
    }

    [TestMethod]
    public void Plan_ABiggerPartyNeverTakesARoomAPersonPicked_HoweverSmallItIs()
    {
        PartyBooking picked = Of(30, Party(Play, "10:30", "12:30", One, PartyRoomSource.Person));
        PartyBooking small = Of(3, Party(Play, "10:30", "12:30", Two, PartyRoomSource.Person));
        PartyBooking big = Of(40, Party(Laser, "11:00", "13:00"));

        Dictionary<Guid, string?> plan = Plan([picked, small, big], rule: Sized);

        Assert.AreEqual(One, RoomOf(picked, plan));
        Assert.AreEqual(Two, RoomOf(small, plan));
        Assert.IsNull(plan[big.Id]);
    }

    [TestMethod]
    public void Plan_ForNewBookingsOnly_SizeDoesntMoveAnOlderParty()
    {
        PartyRoomSetup newOnly = Sized with { SinceUtc = new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc) };
        PartyBooking tooBig = Of(30, Auto(Play, "10:30", "12:30", One));
        PartyBooking small = Of(5, Auto(Play, "14:00", "16:00", One));
        PartyBooking later = Of(18, Party(Play, "14:30", "16:30", bookedDay: 20));

        Dictionary<Guid, string?> plan = Plan([tooBig, small, later], rule: newOnly);

        Assert.AreEqual(One, RoomOf(tooBig, plan));
        Assert.AreEqual(One, RoomOf(small, plan));
        Assert.AreEqual(Two, plan[later.Id]);
    }

    // As a higher rule's party already does for its first choice.
    [TestMethod]
    public void Plan_ForNewBookingsOnly_APartyThatOnlyFitsOneRoomMovesAnOlderOneOutOfIt()
    {
        PartyRoomSetup newOnly = Sized with { SinceUtc = new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc) };
        PartyBooking small = Of(5, Auto(Play, "10:30", "12:30", Two));
        PartyBooking big = Of(30, Party(Play, "11:00", "13:00", bookedDay: 20));

        Dictionary<Guid, string?> plan = Plan([small, big], rule: newOnly);

        Assert.AreEqual(One, plan[small.Id]);
        Assert.AreEqual(Two, plan[big.Id]);
    }

    [TestMethod]
    public void Plan_AgainWithNothingChanged_MovesNobody()
    {
        Random random = new(158);
        string[] types = [Laser, Play, "1 Hour Shoot & Slide"];
        PartyRoomSetup three = Sized with
        {
            Rooms = [One, Two, Three],
            Rules = [WholeVenueRule, LaserRule with { FromMinutes = 25 }, OthersRule with { Rooms = [One, Three, Two] }],
            Holds = new Dictionary<string, int> { [One] = 20, [Two] = 45 }
        };

        PartyRoomSetup single = three with { Rules = [WholeVenueRule, LaserRule with { Rooms = [Two] }, OthersRule with { Rooms = [One, Two] }] };
        PartyRoomSetup[] setups = [Sized, three, single, single with { Rules = [WholeVenueRule, LaserRule, OthersRule] }];

        for (int run = 0; run < 4000; run++)
        {
            PartyRoomSetup setup = setups[run % 4] with { SinceUtc = run % 3 == 0 ? new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc) : null };
            PartyBooking[] parties = [.. Enumerable.Range(0, random.Next(2, 8)).Select(_ =>
            {
                int start = random.Next(20, 34);
                string? room = random.Next(3) == 0 ? null : setup.Rooms[random.Next(setup.Rooms.Count)];
                PartyRoomSource source = room is null ? PartyRoomSource.NotChosen : random.Next(4) == 0 ? PartyRoomSource.Person : PartyRoomSource.Automatic;

                string type = types[Math.Min(2, random.Next(9) / 4)];

                // An older one of these that loses its room to a new time gets the whole venue at the next save.
                int bookedDay = random.Next(type.Contains("Shoot") ? 10 : 1, 20);

                return Of(random.Next(0, 55), Party(type, $"{start / 2}:{start % 2 * 3}0", $"{(start + 4) / 2}:{start % 2 * 3}0",
                    room, source, bookedDay: bookedDay));
            })];

            string?[] start = [.. parties.Select(x => $"{x.Room} {x.RoomSource}")];
            Apply(parties, Places(parties, [parties[0]], setup, null, null));
            string?[] before = [.. parties.Select(x => x.Room)];
            Apply(parties, Places(parties, null, setup, null, null));

            CollectionAssert.AreEqual(before, parties.Select(x => x.Room).ToArray(),
                $"Run {run}: " + string.Join("; ", parties.Select((x, i) => $"{x.PartyType} {x.StartUtc:HH:mm} {x.ExpectedChildren} day {x.CreateDate.Day}: {start[i]} > {before[i]} > {x.Room}")));
        }
    }

    private static void Apply(PartyBooking[] parties, Dictionary<Guid, PartyPlace> plan)
    {
        foreach (PartyBooking party in parties.Where(x => plan.ContainsKey(x.Id)))
        {
            party.Room = plan[party.Id].Room;
            party.RoomSource = plan[party.Id].WholeVenue ? PartyRoomSource.WholeVenue : PartyRoomSource.Automatic;
        }
    }
}
