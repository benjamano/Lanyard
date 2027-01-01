using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Services.Parties;

[TestClass]
public class PartyChangesMissedTests
{
    private const string Check = "Check yours, then save again.";
    private const string Add = "Add what’s missing to yours, then save again.";

    private static IEnumerable<object[]> Cases()
    {
        static object[] Case(Action<PartyBooking> mine, Action<PartyBooking> theirs, string says) => [mine, theirs, says];

        yield return Case(x => x.ContactPhone = "1", x => x.ContactPhone = "01234 567890",
            $"Someone else has changed the phone number to “01234 567890” since you opened this. {Check}");
        yield return Case(x => x.Notes = "Own cake", x => x.Notes = "Cake arrives at 2",
            $"Someone else has changed the notes to “Cake arrives at 2” since you opened this. {Add}");
        yield return Case(x => x.Notes = "Own cake", x => x.Notes = null,
            $"Someone else has cleared the notes since you opened this. {Check}");
        yield return Case(x => x.AllergyNotes = "Nuts", x => x.AllergyNotes = "Egg",
            $"Someone else has changed the allergies to “Egg” since you opened this. {Add}");
        // Only the boxes they changed, whichever of the group I did.
        yield return Case(x => x.LaserTagTimeUtc = x.StartUtc.AddMinutes(20), x => (x.StartUtc, x.EndUtc) = (x.StartUtc.AddDays(1).AddHours(1), x.EndUtc.AddDays(1).AddHours(1)),
            $"Someone else has changed the date to “Sunday 17 January”, the arrival time to “12:00” and the finish time to “14:00” since you opened this. {Check}");
        yield return Case(x => x.EndUtc = x.EndUtc.AddMinutes(30), x => (x.Room, x.RoomSource) = ("Party room 2", PartyRoomSource.Person),
            $"Someone else has changed the room to “Party room 2” since you opened this. {Check}");
        yield return Case(x => x.ContactName = "Rachel Osei", x => (x.ContactPhone, x.ContactEmail) = ("2", null),
            $"Someone else has changed the phone number to “2” and cleared the email address since you opened this. {Check}");
        yield return Case(x => x.TotalPrice = 250, x => x.DepositAmount = 75.5m,
            $"Someone else has changed the deposit to “£75.50” since you opened this. {Check}");
        yield return Case(x => x.ExpectedAdults = 3, x => x.ExpectedChildren = 20,
            $"Someone else has changed the number of children to “20” since you opened this. {Check}");
        yield return Case(x => x.ExpectedChildren = 12, x => (x.HireKind, x.ExpectedChildren) = (PrivateHireKind.PlayOnly, 15),
            $"Someone else has changed the number of guests to “15” since you opened this. {Check}");
        yield return Case(x => x.ChildAgeTurning = 8, x => x.HireKind = PrivateHireKind.LaserTagOnly,
            $"Someone else has changed the booking to “Private hire: Laser tag only” since you opened this. {Check}");
        yield return Case(x => x.PartyHostUserId = "a", x => (x.PartyHostUserId, x.PartyHost) = ("b", new UserProfile { Id = "b", FirstName = "Sam", LastName = "Reed" }),
            $"Someone else has changed the host to “Sam Reed” since you opened this. {Check}");
    }

    [TestMethod]
    [DynamicData(nameof(Cases))]
    public void TheSameThingChangedByTwoPeople_SaysWhatTheirsIs(Action<PartyBooking> change, Action<PartyBooking> theirs, string says)
    {
        PartyBooking mine = Booking(), latest = Booking();
        change(mine);
        theirs(latest);

        PartyChangesMissed missed = PartyChangesMissed.Find(mine, Booking(), latest, null);

        Assert.AreEqual(says, string.Join("|", missed.Messages.Select(x => x.Text)));
        Assert.IsEmpty(PartyChangesMissed.Find(mine, missed.Seen, latest, null).Messages, "Saving again is a choice.");
    }

    [TestMethod]
    public void ChangedAgainBetweenTheTwoPresses_ShowsTheNewOne()
    {
        PartyBooking mine = Booking(), latest = Booking();
        (mine.ContactPhone, latest.ContactPhone) = ("1", "2");
        PartyChangesMissed first = PartyChangesMissed.Find(mine, Booking(), latest, null);

        latest.ContactPhone = "3";
        PartyChangesMissed second = PartyChangesMissed.Find(mine, first.Seen, latest, null);

        Assert.Contains("“3”", second.Messages.Single().Text);
    }

    [TestMethod]
    public void SomethingElseChangedByTwoPeople_IsSaidOnItsOwn()
    {
        PartyBooking mine = Booking(), latest = Booking();
        (mine.Notes, mine.ContactPhone) = ("Own cake", "1");
        (latest.Notes, latest.ContactPhone, latest.TotalPrice) = ("No balloons", "2", 300);

        CollectionAssert.AreEqual(new[] { PartyDetails.Contact, PartyDetails.Notes },
            PartyChangesMissed.Find(mine, Booking(), latest, null).Messages.Select(x => x.Details).ToArray());
        Assert.HasCount(1, PartyChangesMissed.Find(mine, Booking(), latest, null, PartyDetails.Notes).Messages, "Only what's on the card being saved.");
    }

    [TestMethod]
    public void NothingIsSaid_WhenMineHasAllOfTheirs()
    {
        PartyBooking mine = Booking(), latest = Booking();
        (mine.ContactPhone, mine.ContactName) = ("2", "Rachel Osei");
        latest.ContactPhone = "2";

        Assert.IsEmpty(PartyChangesMissed.Find(mine, Booking(), latest, null).Messages);
    }

    // The save says to reload, and saving again would never work.
    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(-1, 1)]
    public void OnceTheParentHasConfirmed_ItIsLeftToTheSave(int minutesAfterOpening, int messages)
    {
        PartyBooking mine = Booking(), latest = Booking();
        mine.UpdateDate = new DateTime(2027, 1, 4, 9, 0, 0, DateTimeKind.Utc);
        (mine.ExpectedChildren, latest.ExpectedChildren) = (12, 14);

        Assert.HasCount(messages, PartyChangesMissed.Find(mine, Booking(), latest, mine.UpdateDate.Value.AddMinutes(minutesAfterOpening)).Messages);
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
        ContactEmail = "sam@example.com",
        Notes = "Bring candles",
        ExpectedChildren = 10,
        TotalPrice = 200,
        DepositAmount = 50
    };
}
