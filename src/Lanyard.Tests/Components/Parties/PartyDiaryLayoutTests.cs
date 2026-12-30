using Lanyard.App.Components.Parties.Diary;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.WhatsOn;
using Lanyard.Infrastructure.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Components.Parties;

[TestClass]
public class PartyDiaryLayoutTests
{
    // Before the clocks change, so venue-local time equals UTC.
    private static readonly DateOnly Date = new(2026, 3, 14);
    private static readonly string[] Rooms = ["Room 1", "Room 2"];

    private static DateTime At(string time) => DateTime.SpecifyKind(Date.ToDateTime(TimeOnly.Parse(time)), DateTimeKind.Utc);

    private static int M(string time) => (int)TimeOnly.Parse(time).ToTimeSpan().TotalMinutes;

    private static WhatsOnItem Party(string title, string from, string to, string? room, bool whole = false, bool hire = false, bool cancelled = false) => new()
    {
        Kind = WhatsOnKind.Party,
        Id = Guid.NewGuid(),
        Title = title,
        StartUtc = At(from),
        EndUtc = At(to),
        Room = room,
        TakesWholeVenue = whole,
        CountsGuests = hire || whole,
        IsCancelled = cancelled
    };

    private static PartyDiaryLayout.Day Build(IReadOnlyList<WhatsOnItem> items, string? now = null, bool past = false, string[]? rooms = null) =>
        PartyDiaryLayout.Build(Date, items, rooms ?? Rooms, now is null ? null : M(now), past);

    private static List<PartyDiaryLayout.Gap> GapsOf(PartyDiaryLayout.Day day, string room) => day.Columns.Single(x => x.Room == room).Gaps;

    [TestMethod]
    public void EmptyDay_IsFreeAllDayInEveryRoom()
    {
        PartyDiaryLayout.Day day = Build([]);

        CollectionAssert.AreEqual(Rooms, day.Columns.Select(x => x.Room).ToList());
        CollectionAssert.AreEqual(new[] { new PartyDiaryLayout.Gap(M("10:00"), M("18:00")) }, GapsOf(day, "Room 1"));
    }

    [TestMethod]
    public void NoRooms_HasOneColumnThatCanStillBeBooked()
    {
        PartyDiaryLayout.Day day = Build([Party("Ava", "11:00", "13:00", null)], rooms: []);

        PartyDiaryLayout.Column only = day.Columns.Single();
        Assert.AreEqual(PartyDiaryColumnKind.Unplaced, only.Kind);
        CollectionAssert.AreEqual(new[] { new PartyDiaryLayout.Gap(M("10:00"), M("11:00")), new PartyDiaryLayout.Gap(M("13:00"), M("18:00")) }, only.Gaps);
    }

    [TestMethod]
    public void Columns_PutUnplacedFirstAndTypedRoomsLast()
    {
        PartyDiaryLayout.Day day = Build(
        [
            Party("A", "11:00", "13:00", "table 4"), Party("B", "11:00", "13:00", null),
            Party("C", "11:00", "13:00", " room  1"), Party("D", "11:00", "13:00", null, hire: true)
        ]);

        CollectionAssert.AreEqual(
            new[] { PartyDiaryColumnKind.Unplaced, PartyDiaryColumnKind.Hire, PartyDiaryColumnKind.Room, PartyDiaryColumnKind.Room, PartyDiaryColumnKind.Room },
            day.Columns.Select(x => x.Kind).ToList());
        CollectionAssert.AreEqual(new[] { null, null, "Room 1", "Room 2", "table 4" }, day.Columns.Select(x => x.Room).ToList());
        Assert.AreEqual("C", day.Columns[2].Blocks.Single().Item.Title);
    }

    [TestMethod]
    public void Gaps_AreAnHourOrMoreAndNeverInThePast()
    {
        WhatsOnItem[] items = [Party("A", "11:30", "13:00", "Room 1"), Party("B", "13:45", "15:00", "Room 1")];

        CollectionAssert.AreEqual(new[] { new PartyDiaryLayout.Gap(M("10:00"), M("11:30")), new PartyDiaryLayout.Gap(M("15:00"), M("18:00")) }, GapsOf(Build(items), "Room 1"));

        // From the next quarter of an hour today, and none at all once the day is over.
        CollectionAssert.AreEqual(new[] { new PartyDiaryLayout.Gap(M("15:15"), M("18:00")) }, GapsOf(Build(items, now: "15:07"), "Room 1"));
        Assert.IsEmpty(GapsOf(Build(items, past: true), "Room 1"));
    }

    [TestMethod]
    public void WholeVenueHire_CrossesEveryRoomOnlyWhileNothingElseIsOn()
    {
        WhatsOnItem hire = Party("Hire", "15:00", "17:00", null, whole: true);

        PartyDiaryLayout.Day alone = Build([hire, Party("A", "11:00", "13:00", "Room 1")]);
        Assert.HasCount(1, alone.Whole);
        CollectionAssert.AreEqual(new[] { new PartyDiaryLayout.Gap(M("10:00"), M("15:00")), new PartyDiaryLayout.Gap(M("17:00"), M("18:00")) }, GapsOf(alone, "Room 2"));
        Assert.IsEmpty(alone.Clashes);

        PartyDiaryLayout.Day shared = Build([hire, Party("A", "16:00", "18:00", "Room 1")]);
        Assert.IsEmpty(shared.Whole);
        Assert.AreEqual(PartyDiaryColumnKind.WholeVenue, shared.Columns[0].Kind);
        Assert.IsNull(shared.Clashes.Single().Room);
    }

    [TestMethod]
    public void Clashes_AreLivePartiesInTheSameRoomAtTheSameTime()
    {
        PartyDiaryLayout.Day day = Build(
        [
            Party("A", "11:00", "13:00", "Room 1"), Party("B", "12:30", "14:30", "room 1"), Party("C", "14:30", "16:00", "Room 1"),
            Party("D", "11:00", "13:00", "Room 2"), Party("E", "11:00", "13:00", "Room 2", cancelled: true),
            Party("F", "11:00", "13:00", null), Party("G", "11:00", "13:00", null)
        ]);

        PartyDiaryLayout.Clash clash = day.Clashes.Single();
        Assert.AreEqual("A and B overlap in Room 1 from 12:30 to 13:00", string.Join(' ', PartyDiaryText.Clash(clash).Who, PartyDiaryText.Clash(clash).Where));
    }

    [TestMethod]
    public void ARoomHeldForPartOfAParty_IsFreeForTheRest()
    {
        WhatsOnItem laser = Party("Laser", "12:55", "14:55", "Room 1") with { RoomStartUtc = At("13:20"), RoomEndUtc = At("14:20") };

        Assert.IsEmpty(Build([Party("A", "11:00", "13:00", "Room 1"), laser, Party("B", "14:20", "16:00", "Room 1")]).Clashes);

        PartyDiaryLayout.Clash clash = Build([Party("A", "11:00", "13:30", "Room 1"), laser]).Clashes.Single();
        Assert.AreEqual((At("13:20"), At("13:30")), (clash.FromUtc, clash.ToUtc));

        Assert.AreEqual(new PartyDiaryLayout.Availability(true, "Free until 13:20"), PartyDiaryLayout.ForRoom("Room 1", At("11:00"), At("13:00"), [laser]));
        Assert.AreEqual(new PartyDiaryLayout.Availability(false, "Taken until 14:20"), PartyDiaryLayout.ForRoom("Room 1", At("14:00"), At("15:00"), [laser]));
    }

    [TestMethod]
    public void NeedRoom_ListsPartiesTheRulesFoundNoRoomFor()
    {
        WhatsOnItem late = Party("Late", "15:00", "17:00", null) with { NeedsRoom = true };
        WhatsOnItem early = Party("Early", "11:00", "13:00", null) with { NeedsRoom = true };

        CollectionAssert.AreEqual(new[] { "Early", "Late" }, Build([late, early, Party("Not placed", "11:00", "13:00", null)]).NeedRoom.Select(x => x.Title).ToArray());
        Assert.AreEqual("Late", Build([late, early], now: "12:00").NeedRoom.Single().Title);
        Assert.IsEmpty(Build([late, early], past: true).NeedRoom);
        Assert.IsEmpty(Build([early, Party("Whole", "11:00", "13:00", null, whole: true)]).NeedRoom, "The clash with the whole-venue party already says so.");
    }

    [TestMethod]
    public void NeedsRoom_SaysWhetherItsTheTimeOrTheSize()
    {
        WhatsOnItem party = Party("Leo", "11:00", "13:00", null) with { NeedsRoom = true, Children = 52, ShortTitle = "Leo, 7" };
        static string Text(WhatsOnItem item) => string.Join(' ', PartyDiaryText.NeedsRoom(item).Who, PartyDiaryText.NeedsRoom(item).Why);

        Assert.AreEqual("No room is free for Leo from 11:00 to 13:00", Text(party));
        Assert.AreEqual("No room is big enough for Leo (52 children)", Text(party with { NoRoomIsBigEnough = true, RoomsTooSmall = ["A", "B"] }));
        Assert.AreEqual("A is too small for Leo (52 children)", Text(party with { RoomsTooSmall = ["A"] }));
        Assert.AreEqual("A, B and C are too small for Leo (52 children)", Text(party with { RoomsTooSmall = ["A", "B", "C"] }));
    }

    [TestMethod]
    public void TooBig_SaysWhichRoomsAPartyIsTooBigFor()
    {
        PartyNeedingRoom party = new(Guid.NewGuid(), "Leo, turning 7", At("11:00"), 30, []);

        Assert.IsNull(PartyDiaryText.TooBig(party), "Its rooms were only taken.");
        Assert.AreEqual("30 children, too big for A and B", PartyDiaryText.TooBig(party with { TooBigFor = ["A", "B"] }));
        Assert.AreEqual("1 guest, no room is big enough", PartyDiaryText.TooBig(party with { Children = 1, CountsGuests = true, TooBigFor = ["A"], NoRoomIsBigEnough = true }));
    }

    [TestMethod]
    public void ForRoom_SaysWhenItIsFreeOrTaken()
    {
        WhatsOnItem mine = Party("Mine", "11:00", "13:00", "Room 1");
        WhatsOnItem[] items =
        [
            mine, Party("A", "12:00", "14:00", "Room 2"), Party("B", "14:00", "16:00", "Room 2"),
            Party("C", "15:00", "17:00", "Room 1"), Party("D", "11:00", "13:00", "Room 3", cancelled: true)
        ];

        PartyDiaryLayout.Availability For(string room) => PartyDiaryLayout.ForRoom(room, mine.StartUtc, mine.EndUtc, items, mine.Id);

        Assert.AreEqual(new PartyDiaryLayout.Availability(true, "Free until 15:00"), For("Room 1"));
        Assert.AreEqual(new PartyDiaryLayout.Availability(false, "Taken until 16:00"), For("Room 2"), "One party straight after another keeps it taken.");
        Assert.AreEqual(new PartyDiaryLayout.Availability(true, "Free"), For("Room 3"));
    }

    [TestMethod]
    [DataRow("ava", true)]
    [DataRow("sam p", true)]
    [DataRow("07700900", true)]
    [DataRow("+44 7700 900123", true)]
    [DataRow("900 124", false)]
    [DataRow("leo", false)]
    [DataRow("room 0", false)]
    public void Search_MatchesNamesAndPhoneNumbers(string search, bool found)
    {
        PartyBooking party = new() { CompanyId = 1, LocationId = 1, ChildName = "Ava Smith", ContactName = "Sam Parent", ContactPhone = "07700 900123" };

        Assert.AreEqual(found, PartySearch.Matches(party, search));
    }

    [TestMethod]
    public void CancelledHireOfTheWholeVenue_OnlyFillsTheRoomsItIsDrawnAcross()
    {
        WhatsOnItem hire = Party("Scouts", "15:00", "18:00", null, whole: true, cancelled: true);

        Assert.AreEqual(M("15:00"), GapsOf(Build([hire]), "Room 2").Single().End, "Drawn across every room, so nothing can sit underneath.");
        Assert.AreEqual(M("18:00"), GapsOf(Build([hire, Party("Ava", "16:00", "17:00", "Room 1")]), "Room 2").Single().End, "In a column of its own.");
    }

    [TestMethod]
    public void ParseDay_WaitsForAWholeYear()
    {
        Assert.IsNull(PartyDiaryText.ParseDay("0002-01-16"));
        Assert.IsNull(PartyDiaryText.ParseDay("0202-01-16"));
        Assert.IsNull(PartyDiaryText.ParseDay(""));
        Assert.AreEqual(new DateOnly(2027, 1, 16), PartyDiaryText.ParseDay("2027-01-16"));
    }
}
