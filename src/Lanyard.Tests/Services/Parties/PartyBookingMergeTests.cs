using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyBookingMergeTests
{
    [TestMethod]
    public void DifferentDetails_AreBothKept()
    {
        PartyBooking mine = Booking(), latest = Booking();
        mine.Notes = "Own cake";
        latest.ContactPhone = "07700 900999";
        latest.AllergyNotes = "Nuts";
        latest.ExpectedChildren = 20;

        (PartyBooking merged, PartyDetails both) = PartyBookingMerge.Merge(mine, Booking(), latest);

        Assert.AreEqual(PartyDetails.None, both);
        Assert.AreEqual("Own cake", merged.Notes);
        Assert.AreEqual("07700 900999", merged.ContactPhone);
        Assert.AreEqual("Nuts", merged.AllergyNotes);
        Assert.AreEqual(20, merged.ExpectedChildren);
    }

    [TestMethod]
    public void HalvesThatOnlyMakeSenseTogether_AreNeverJoined()
    {
        (PartyDetails Details, Action<PartyBooking> Mine, Action<PartyBooking> Theirs)[] cases =
        [
            (PartyDetails.Place, x => Move(x, 1, 0), x => Move(x, 0, 2)),
            (PartyDetails.Place, x => x.EndUtc = x.EndUtc.AddHours(-1), x => x.LaserTagTimeUtc = x.EndUtc.AddMinutes(-20)),
            (PartyDetails.Place, x => x.LocationId = 2, x => (x.Room, x.RoomSource) = ("Room 2", PartyRoomSource.Person)),
            (PartyDetails.Kind, x => x.HireKind = PrivateHireKind.LaserTagOnly, x => x.ChildName = "Isla"),
            (PartyDetails.Guests, x => x.ExpectedChildren = 12, x => x.ExpectedAdults = 4),
            (PartyDetails.Contact, x => x.ContactName = "Rachel Osei", x => x.ContactPhone = "07700 900999"),
            (PartyDetails.Price, x => x.TotalPrice = 100, x => x.DepositAmount = 150),
            (PartyDetails.Allergies, x => x.AllergyNotes = "Nuts", x => x.AllergyNotes = "Egg"),
            (PartyDetails.Notes, x => x.Notes = "Own cake", x => x.Notes = "No balloons")
        ];

        foreach ((PartyDetails details, Action<PartyBooking> change, Action<PartyBooking> theirs) in cases)
        {
            PartyBooking mine = Booking(), latest = Booking();
            change(mine);
            theirs(latest);

            Assert.AreEqual(details, PartyBookingMerge.Merge(mine, Booking(), latest).Both, details.ToString());
        }
    }

    [TestMethod]
    public void TheSameChangeTwice_IsNotAConflict()
    {
        PartyBooking mine = Booking(), latest = Booking();
        mine.Notes = "Own cake ";
        latest.Notes = "Own cake";

        Assert.AreEqual(PartyDetails.None, PartyBookingMerge.Merge(mine, Booking(), latest).Both);
    }

    [TestMethod]
    public void ARoomLanyardMovedItTo_IsKept_AndIsNobodysChange()
    {
        PartyBooking opened = Booking(), mine = Booking(), latest = Booking();
        (opened.Room, opened.RoomSource) = (mine.Room, mine.RoomSource) = ("Room 1", PartyRoomSource.Automatic);
        (latest.Room, latest.RoomSource) = ("Room 2", PartyRoomSource.Automatic);

        Assert.AreEqual("Room 2", PartyBookingMerge.Merge(mine, opened, latest).Merged.Room);

        mine.EndUtc = mine.EndUtc.AddMinutes(30);
        Assert.AreEqual(PartyDetails.None, PartyBookingMerge.Merge(mine, opened, latest).Both);
    }

    [TestMethod]
    public void MovingLocation_LeavesBehindAHostSomeoneChoseAtTheOldOne()
    {
        PartyBooking mine = Booking(), latest = Booking();
        mine.LocationId = 2;
        latest.PartyHostUserId = "sam";

        (PartyBooking merged, PartyDetails both) = PartyBookingMerge.Merge(mine, Booking(), latest);

        Assert.AreEqual(2, merged.LocationId);
        Assert.IsNull(merged.PartyHostUserId);
        Assert.AreEqual(PartyDetails.None, both);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void BecomingAHire_EmptiesTheTimes_ButIsNotAChangeToThem(bool iMadeItAHire)
    {
        PartyBooking opened = Booking(), hire = Booking(), moved = Booking();
        opened.EatTimeUtc = hire.EatTimeUtc = moved.EatTimeUtc = opened.StartUtc.AddHours(1);
        hire.HireKind = PrivateHireKind.PlayOnly;
        Move(moved, 0, 2);

        (PartyBooking merged, PartyDetails both) = iMadeItAHire ? PartyBookingMerge.Merge(hire, opened, moved) : PartyBookingMerge.Merge(moved, opened, hire);

        Assert.AreEqual(PartyDetails.None, both);
        Assert.AreEqual(moved.StartUtc, merged.StartUtc);
        Assert.AreEqual(PrivateHireKind.PlayOnly, merged.HireKind);
    }

    [TestMethod]
    public void MyTimes_WithARoomLanyardChose_KeepTheOneItHasMovedItTo()
    {
        PartyBooking mine = Booking(), latest = Booking();
        (mine.Room, mine.RoomSource) = ("Room 1", PartyRoomSource.Automatic);
        (latest.Room, latest.RoomSource) = ("Room 2", PartyRoomSource.Automatic);
        mine.EndUtc = mine.EndUtc.AddMinutes(30);

        PartyBooking merged = PartyBookingMerge.Merge(mine, latest.Copy(), latest).Merged;

        Assert.AreEqual(("Room 2", PartyRoomSource.Automatic, mine.EndUtc), (merged.Room, merged.RoomSource, merged.EndUtc));
    }

    [TestMethod]
    public void CorrectingTheCapitalsInARoom_IsAChange()
    {
        PartyBooking opened = Booking(), mine = Booking();
        (opened.Room, opened.RoomSource) = ("party room 1", PartyRoomSource.Person);
        (mine.Room, mine.RoomSource) = ("Party Room 1", PartyRoomSource.Person);

        Assert.AreEqual("Party Room 1", PartyBookingMerge.Merge(mine, opened, opened.Copy()).Merged.Room);
    }

    private static void Move(PartyBooking booking, int days, int hours)
    {
        TimeSpan by = new(days, hours, 0, 0);
        (booking.StartUtc, booking.EndUtc) = (booking.StartUtc + by, booking.EndUtc + by);
    }

    private static PartyBooking Booking() => new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111111"),
        CompanyId = 1,
        LocationId = 1,
        StartUtc = new DateTime(2027, 1, 16, 11, 0, 0, DateTimeKind.Utc),
        EndUtc = new DateTime(2027, 1, 16, 13, 0, 0, DateTimeKind.Utc),
        PartyType = "Laser tag",
        ChildName = "Theo",
        ContactName = "Sam Osei",
        ContactPhone = "07700 900171",
        ExpectedChildren = 10,
        TotalPrice = 200,
        DepositAmount = 50
    };
}
