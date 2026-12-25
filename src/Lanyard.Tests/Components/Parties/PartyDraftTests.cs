using Lanyard.App.Components.Parties.Diary;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Components.Parties;

[TestClass]
public class PartyDraftTests
{
    private static readonly DateOnly Day = new(2027, 1, 16);
    private static readonly PartyLocationSettings Timings = new() { LocationId = 1, DefaultLengthMinutes = 120, EatTimeOffsetMinutes = 75, LaserTagOffsetMinutes = 30 };

    private static PartyDraft NewDraft(string start = "12:00", string? room = null)
    {
        PartyDraft draft = PartyDraft.New(1, Day, TimeOnly.Parse(start), room);
        draft.UseTimings(Timings);

        return draft;
    }

    private static PartyBooking Saved() => new()
    {
        Id = Guid.NewGuid(),
        CompanyId = 1,
        LocationId = 1,
        ChildName = "Noah",
        ChildAgeTurning = 6,
        ContactName = "Megan Doyle",
        ContactPhone = "07700 900871",
        ExpectedChildren = 14,
        StartUtc = RotaTime.ToUtc(Day, new TimeOnly(12, 0)),
        EndUtc = RotaTime.ToUtc(Day, new TimeOnly(14, 0)),
        EatTimeUtc = RotaTime.ToUtc(Day, new TimeOnly(13, 15))
    };

    [TestMethod]
    public void New_FollowsTheLocationsTimings_WithoutCountingAsAChange()
    {
        PartyDraft draft = NewDraft();

        Assert.AreEqual(new TimeOnly(14, 0), draft.End);
        Assert.AreEqual(new TimeOnly(13, 15), draft.Eat);
        Assert.AreEqual(new TimeOnly(12, 30), draft.Laser);
        Assert.IsFalse(draft.IsDirty);
    }

    [TestMethod]
    public void SetStart_New_MovesWhatNobodySetAndKeepsTheRestTheSameDistanceAway()
    {
        PartyDraft draft = NewDraft();
        draft.SetEnd(new TimeOnly(14, 30));
        draft.SetEat(null);

        draft.SetStart(new TimeOnly(13, 0));

        Assert.AreEqual(new TimeOnly(15, 30), draft.End, "Set by hand, so it stays two and a half hours long.");
        Assert.IsNull(draft.Eat, "Cleared by hand, so it stays cleared.");
        Assert.AreEqual(new TimeOnly(13, 30), draft.Laser);
    }

    [TestMethod]
    public void SetStart_Saved_LeavesTheOtherTimesAlone()
    {
        PartyDraft draft = PartyDraft.From(Saved());
        draft.UseTimings(Timings);

        draft.SetStart(new TimeOnly(12, 30));

        Assert.AreEqual(new TimeOnly(14, 0), draft.End);
        Assert.AreEqual(new TimeOnly(13, 15), draft.Eat);
        Assert.IsNull(draft.Laser);
    }

    [TestMethod]
    public void From_SavedAgainUnchanged_KeepsEveryTime()
    {
        PartyBooking saved = Saved();
        PartyDraft draft = PartyDraft.From(saved);

        PartyBooking booking = draft.ToBooking();

        Assert.IsFalse(draft.IsDirty);
        Assert.AreEqual((saved.Id, saved.StartUtc, saved.EndUtc, saved.EatTimeUtc, (DateTime?)null),
            (booking.Id, booking.StartUtc, booking.EndUtc, booking.EatTimeUtc, booking.LaserTagTimeUtc));
    }

    [TestMethod]
    public void EndChoices_NeverRunPastMidnight()
    {
        CollectionAssert.AreEqual(new[] { new TimeOnly(13, 30), new TimeOnly(14, 0), new TimeOnly(14, 30) }, NewDraft().EndChoices.ToArray());
        CollectionAssert.AreEqual(new[] { new TimeOnly(23, 30) }, NewDraft("22:00").EndChoices.ToArray());
    }

    [TestMethod]
    public void Check_OnlyLooksAtThePartsAsked()
    {
        PartyDraft draft = NewDraft();

        Assert.AreEqual(0, draft.Check(PartyPart.When | PartyPart.Room).Count);
        CollectionAssert.AreEquivalent(
            new[] { nameof(PartyDraft.ChildName), nameof(PartyDraft.Children), nameof(PartyDraft.ContactName), nameof(PartyDraft.ContactPhone) },
            draft.Check(PartyPart.Child | PartyPart.Guests | PartyPart.Contact).Keys);
    }

    [TestMethod]
    public void Check_PrivateHire_DoesNotAskForAChildOrPartyTimes()
    {
        PartyDraft draft = NewDraft();
        draft.HireKind = PrivateHireKind.LaserTagAndPlay;
        draft.SetLaser(new TimeOnly(20, 0));

        Assert.AreEqual(0, draft.Check(PartyPart.Child | PartyPart.Times).Count);
    }

    [TestMethod]
    public void Check_CatchesTimesOutsideThePartyAndADepositOverThePrice()
    {
        PartyDraft draft = NewDraft();
        draft.SetLaser(new TimeOnly(11, 0));
        draft.SetEat(new TimeOnly(14, 0));
        draft.Price = 100;
        draft.Deposit = 150;

        CollectionAssert.AreEquivalent(new[] { nameof(PartyDraft.Laser), nameof(PartyDraft.Deposit) }, draft.Check(PartyPart.Times | PartyPart.Price).Keys);
    }

    [TestMethod]
    public void ToItem_IsNothingUntilItHasADayAndALength()
    {
        PartyDraft draft = PartyDraft.New(1, null, null, "Party room 1");
        Assert.IsNull(draft.ToItem());

        draft.Date = Day;
        Assert.AreEqual(Guid.Empty, draft.ToItem()?.Id);
        Assert.AreEqual("New party", draft.ToItem()?.Title);

        draft.SetEnd(draft.Start);
        Assert.IsNull(draft.ToItem());
    }
}
