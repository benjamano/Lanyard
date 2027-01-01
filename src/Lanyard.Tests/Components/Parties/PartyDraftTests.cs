using Lanyard.App.Components.Parties.Diary;
using Lanyard.Application.Services.Parties;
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

    private static readonly PartyRoomSetup RoomRules = new(
        [new PartyRoomPick(["shoot"], AnyPrivateHire: true, AllOthers: false, WholeVenue: true, []), new PartyRoomPick([], false, AllOthers: true, false, ["Party room 1"])],
        ["Party room 1"], 30, null);

    private static PartyDraft FutureDraft(string? room = "Party room 1") => PartyDraft.New(1, RotaTime.Today(DateTime.UtcNow).AddDays(30), new TimeOnly(12, 0), room);

    [TestMethod]
    public void AWholeVenueRule_ComesBeforeThePickedRoom_WhileThePartyMatchesIt()
    {
        PartyDraft draft = FutureDraft();
        draft.HireKind = PrivateHireKind.PlayOnly;
        Assert.IsFalse(draft.IsWholeVenueByRule, "automatic rooms are off");
        Assert.AreEqual("Party room 1", draft.ToBooking().Room);

        draft.UseRoomRules(RoomRules);

        Assert.IsTrue(draft.IsWholeVenueByRule);
        Assert.IsTrue(draft.TakesWholeVenue);
        Assert.IsNull(draft.ToBooking().Room);
        StringAssert.EndsWith(draft.Summary, "Whole venue");

        draft.HireKind = null;
        Assert.IsFalse(draft.IsWholeVenueByRule);
        Assert.AreEqual("Party room 1", draft.ToBooking().Room, "the picked room comes back");

        draft.PartyType = "Shoot & Slide";
        Assert.IsTrue(draft.IsWholeVenueByRule);
    }

    [TestMethod]
    public void AWholeVenueRuleForNewBookingsOnly_LeavesAnOlderHireItsRoom_UntilItsTypeChanges()
    {
        PartyBooking saved = Saved();
        DateOnly day = RotaTime.Today(DateTime.UtcNow).AddDays(30);
        (saved.StartUtc, saved.EndUtc) = (RotaTime.ToUtc(day, new TimeOnly(12, 0)), RotaTime.ToUtc(day, new TimeOnly(14, 0)));
        (saved.HireKind, saved.Room, saved.RoomSource, saved.CreateDate) = (PrivateHireKind.PlayOnly, "Party room 1", PartyRoomSource.Person, DateTime.UtcNow.AddDays(-2));

        PartyDraft draft = PartyDraft.From(saved);
        draft.UseRoomRules(RoomRules with { SinceUtc = DateTime.UtcNow.AddDays(-1) });

        Assert.IsFalse(draft.IsWholeVenueByRule);
        Assert.AreEqual("Party room 1", draft.ToBooking().Room);

        draft.HireKind = PrivateHireKind.LaserTagOnly;
        Assert.IsTrue(draft.IsWholeVenueByRule);
    }

    [TestMethod]
    public void TheRuleIsPickedByWhatWillBeSaved_NotATypeLeftFromBeforeItWasAHire()
    {
        PartyDraft draft = FutureDraft();
        draft.UseRoomRules(RoomRules with { Rules = [new PartyRoomPick(["shoot"], false, false, WholeVenue: true, []), RoomRules.Rules[1]] });
        draft.PartyType = "Shoot & Slide";
        Assert.IsTrue(draft.IsWholeVenueByRule);

        draft.HireKind = PrivateHireKind.PlayOnly;

        Assert.IsFalse(draft.IsWholeVenueByRule);
        Assert.AreEqual("Party room 1", draft.ToBooking().Room);
    }

    [TestMethod]
    public void AWholeVenueParty_ThatBecomesAnotherType_IsShownGivingItBack()
    {
        PartyBooking saved = Saved();
        DateOnly day = RotaTime.Today(DateTime.UtcNow).AddDays(30);
        (saved.StartUtc, saved.EndUtc) = (RotaTime.ToUtc(day, new TimeOnly(12, 0)), RotaTime.ToUtc(day, new TimeOnly(14, 0)));
        (saved.PartyType, saved.RoomSource) = ("Shoot & Slide", PartyRoomSource.WholeVenue);
        PartyDraft draft = PartyDraft.From(saved);
        draft.UseRoomRules(RoomRules);
        Assert.IsTrue(draft.TakesWholeVenue);

        draft.PartyType = "Play";

        Assert.IsFalse(draft.TakesWholeVenue);
    }

    [TestMethod]
    public void AHireThatHasStarted_KeepsTheRoomItHas()
    {
        PartyBooking saved = Saved();
        (saved.StartUtc, saved.EndUtc) = (DateTime.UtcNow.AddHours(-30), DateTime.UtcNow.AddHours(-28));
        (saved.HireKind, saved.Room, saved.RoomSource) = (PrivateHireKind.LaserTagAndPlay, "Party room 1", PartyRoomSource.Person);

        PartyDraft draft = PartyDraft.From(saved);
        draft.UseRoomRules(RoomRules);

        Assert.IsFalse(draft.IsWholeVenueByRule);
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

    [TestMethod]
    public void Onto_ChangesOnlyTheEditedPart_AndKeepsWhatSomeoneElseChanged()
    {
        PartyBooking opened = Saved();
        PartyDraft draft = PartyDraft.From(opened);
        draft.Notes = "Bringing a cake";

        PartyBooking latest = Saved();
        latest.Room = "Party room 2";
        latest.StartUtc = opened.StartUtc.AddMinutes(30);

        PartyBooking saved = draft.Onto(latest, PartyPart.Allergies | PartyPart.Notes).ToBooking();

        Assert.AreEqual("Bringing a cake", saved.Notes);
        Assert.AreEqual("Party room 2", saved.Room);
        Assert.AreEqual(latest.StartUtc, saved.StartUtc);
        Assert.AreEqual(latest.Id, saved.Id);
    }

    [TestMethod]
    public void Onto_KeepsWhatSomeoneElseChanged_OnTheSameCard()
    {
        PartyDraft draft = PartyDraft.From(Saved());
        draft.ContactPhone = "07700 900999";
        draft.Price = 300;

        PartyBooking latest = Saved();
        latest.Notes = "Own cake";
        latest.ExpectedChildren = 25;
        latest.PaymentNotes = "By card";

        PartyBooking saved = draft.Onto(latest, PartyPart.All).ToBooking();

        Assert.AreEqual("07700 900999", saved.ContactPhone);
        Assert.AreEqual(300, saved.TotalPrice);
        Assert.AreEqual("Own cake", saved.Notes);
        Assert.AreEqual(25, saved.ExpectedChildren);
        Assert.AreEqual("By card", saved.PaymentNotes);
    }

    [TestMethod]
    public void ChangesMissed_SavingAgain_KeepsMyRoomAndTimes()
    {
        PartyBooking opened = Saved(), latest = Saved();
        (opened.Room, opened.RoomSource) = ("Party room 1", PartyRoomSource.Person);
        (latest.Room, latest.RoomSource) = ("Party room 2", PartyRoomSource.Person);
        PartyDraft draft = PartyDraft.From(opened);
        draft.Date = Day.AddDays(7);
        const PartyPart card = PartyPart.When | PartyPart.Room | PartyPart.Times;

        Assert.Contains("the room to “Party room 2”", draft.ChangesMissed(latest, card, null).Single().Text);
        Assert.IsEmpty(draft.ChangesMissed(latest, card, null));

        PartyBooking saved = draft.Onto(latest, card).ToBooking();
        Assert.AreEqual("Party room 1", saved.Room);
        Assert.AreEqual(Day.AddDays(7), RotaTime.LocalDate(saved.StartUtc));
    }

    [TestMethod]
    public void ChangesMissed_GoingBackToTheRoomItHad_IsAlsoMyChoice()
    {
        PartyBooking opened = Saved(), latest = Saved();
        (opened.Room, opened.RoomSource) = ("Party room 1", PartyRoomSource.Person);
        (latest.Room, latest.RoomSource) = ("Party room 3", PartyRoomSource.Person);
        PartyDraft draft = PartyDraft.From(opened);
        draft.ChooseRoom("Party room 2");
        Assert.HasCount(1, draft.ChangesMissed(latest, PartyPart.Room, null));

        draft.ChooseRoom("Party room 1");

        Assert.AreEqual("Party room 1", draft.Onto(latest, PartyPart.Room).ToBooking().Room);
    }

    [TestMethod]
    public void ChangesMissed_LeavesOutWhatIsNotOnTheCard()
    {
        PartyBooking latest = Saved();
        latest.PartyHostUserId = "sam";
        PartyDraft draft = PartyDraft.From(Saved());

        // The form empties a host who has left, whichever card is open.
        draft.HostUserId = "gone";
        draft.ContactPhone = "07700 900999";

        Assert.IsEmpty(draft.ChangesMissed(latest, PartyPart.Contact, null));
    }

    [TestMethod]
    public void Onto_TakesTheDateAndTimesTogether()
    {
        PartyBooking opened = Saved();
        PartyDraft draft = PartyDraft.From(opened);
        draft.Date = Day.AddDays(7);

        PartyBooking latest = Saved();
        latest.StartUtc = opened.StartUtc.AddHours(2);
        latest.EndUtc = opened.EndUtc.AddHours(2);

        PartyBooking saved = draft.Onto(latest, PartyPart.When | PartyPart.Room).ToBooking();

        Assert.AreEqual(opened.StartUtc.AddDays(7), saved.StartUtc);
        Assert.AreEqual(opened.EndUtc.AddDays(7), saved.EndUtc);
    }

    [TestMethod]
    public void Onto_MovingLocation_LeavesBehindAHostSomeoneChoseAtTheOldOne()
    {
        PartyBooking opened = Saved(), latest = Saved();
        opened.PartyHostUserId = null;
        latest.PartyHostUserId = "sam";
        PartyDraft draft = PartyDraft.From(opened);
        draft.MoveTo(2);

        PartyBooking saved = draft.Onto(latest, PartyPart.All).ToBooking();

        Assert.AreEqual(2, saved.LocationId);
        Assert.IsNull(saved.PartyHostUserId);
    }

    [TestMethod]
    public void Onto_RemembersWhenItWasOpened_OnlyForWhatAParentCanAnswer()
    {
        PartyBooking opened = Saved(), latest = Saved();
        opened.UpdateDate = new DateTime(2027, 1, 4, 9, 0, 0, DateTimeKind.Utc);
        latest.UpdateDate = opened.UpdateDate.Value.AddHours(1);
        PartyDraft draft = PartyDraft.From(opened);

        Assert.AreEqual(opened.UpdateDate, draft.Onto(latest, PartyPart.Allergies | PartyPart.Notes).ToBooking().UpdateDate);
        Assert.AreEqual(latest.UpdateDate, draft.Onto(latest, PartyPart.Room).ToBooking().UpdateDate);
    }

    [TestMethod]
    public void Onto_EveryPart_CarriesTheWholeForm()
    {
        PartyBooking latest = Saved();
        PartyDraft draft = PartyDraft.From(Saved());
        draft.LocationId = 2;
        draft.Date = Day.AddDays(1);
        draft.SetStart(new TimeOnly(13, 0));
        draft.SetEnd(new TimeOnly(15, 30));
        draft.SetEat(new TimeOnly(14, 15));
        draft.SetLaser(new TimeOnly(13, 30));
        draft.Room = "Party room 1";
        draft.PartyType = "Laser + Play";
        draft.Menu = PartyMenuType.Cold;
        draft.HostUserId = "host";
        draft.ChildName = "Isla";
        draft.Turning = 8;
        draft.Children = 18;
        draft.Adults = 12;
        draft.ContactName = "Rachel Osei";
        draft.ContactPhone = "07700 900171";
        draft.ContactEmail = "rachel@example.com";
        draft.Allergies = "Gluten";
        draft.Notes = "Own cake";
        draft.Price = 252;
        draft.Deposit = 50;
        draft.PaymentNotes = "By card";

        PartyBooking expected = draft.ToBooking();
        PartyBooking actual = draft.Onto(latest, PartyPart.All).ToBooking();
        expected.Id = actual.Id;

        foreach (System.Reflection.PropertyInfo property in typeof(PartyBooking).GetProperties().Where(x => x.CanWrite && (x.PropertyType.IsValueType || x.PropertyType == typeof(string))))
        {
            Assert.AreEqual(property.GetValue(expected), property.GetValue(actual), property.Name);
        }
    }

    [TestMethod]
    public void PartsToFix_NamesEveryPartAnImportLeftBlank()
    {
        PartyBooking imported = Saved();
        imported.ContactPhone = string.Empty;
        imported.ExpectedChildren = 0;

        Assert.AreEqual(PartyPart.Contact | PartyPart.Guests, PartyDraft.From(imported).PartsToFix());
        Assert.AreEqual(PartyPart.None, PartyDraft.From(Saved()).PartsToFix());
    }

    [TestMethod]
    public void AClearedTime_HasToBeFilledInAgain()
    {
        PartyDraft draft = PartyDraft.From(Saved());

        draft.ClearEnd();

        Assert.IsTrue(draft.IsDirty);
        Assert.AreEqual("Choose a time.", draft.Check(PartyPart.When)[nameof(PartyDraft.End)]);

        draft.SetEnd(new TimeOnly(14, 0));

        Assert.IsFalse(draft.IsDirty);
        Assert.AreEqual(0, draft.Check(PartyPart.When).Count);
    }

    [TestMethod]
    public void ToBooking_SaysWhoChoseTheRoom()
    {
        Assert.AreEqual(PartyRoomSource.NotChosen, NewDraft().ToBooking().RoomSource);
        Assert.AreEqual(PartyRoomSource.Person, NewDraft(room: "Party Room 1").ToBooking().RoomSource);

        PartyBooking saved = Saved();
        (saved.Room, saved.RoomSource) = ("Party Room 2", PartyRoomSource.Automatic);
        PartyDraft draft = PartyDraft.From(saved);
        Assert.AreEqual(PartyRoomSource.Automatic, draft.ToBooking().RoomSource);

        draft.Room = null;
        Assert.AreEqual(PartyRoomSource.Person, draft.ToBooking().RoomSource);
    }

    [TestMethod]
    public void MoveTo_ClearsTheRoom_AndBringsItBackWithTheLocation()
    {
        PartyBooking saved = Saved();
        (saved.Room, saved.RoomSource) = ("Party Room 2", PartyRoomSource.Automatic);
        PartyDraft draft = PartyDraft.From(saved);

        draft.MoveTo(saved.LocationId + 1);
        Assert.IsNull(draft.Room);

        draft.MoveTo(saved.LocationId);
        Assert.AreEqual("Party Room 2", draft.ToBooking().Room);
        Assert.AreEqual(PartyRoomSource.Automatic, draft.ToBooking().RoomSource);
    }

    [TestMethod]
    [DataRow("Shoot & Slide", true)]
    [DataRow("Laser exclusive", false)]
    public void AnImportedHire_GoesByTheRuleForItsJustStepType(string type, bool wholeVenue)
    {
        PartyBooking saved = Saved();
        DateOnly day = RotaTime.Today(DateTime.UtcNow).AddDays(30);
        (saved.StartUtc, saved.EndUtc) = (RotaTime.ToUtc(day, new TimeOnly(12, 0)), RotaTime.ToUtc(day, new TimeOnly(14, 0)));
        (saved.ExternalRef, saved.PartyType, saved.HireKind) = ("R1", type, PrivateHireKind.PlayOnly);
        (saved.Room, saved.RoomSource, saved.CreateDate) = ("Party room 1", PartyRoomSource.Person, DateTime.UtcNow);
        PartyRoomPick shoot = new(["shoot"], AnyPrivateHire: false, AllOthers: false, WholeVenue: true, []);
        PartyRoomPick laser = new(["laser"], AnyPrivateHire: false, AllOthers: false, WholeVenue: false, ["Party room 1"]);
        PartyRoomPick hires = new([], AnyPrivateHire: true, AllOthers: false, WholeVenue: !wholeVenue, ["Party room 1"]);

        PartyDraft draft = PartyDraft.From(saved);
        draft.UseRoomRules(RoomRules with { Rules = [shoot, laser, hires] });

        Assert.AreEqual(wholeVenue, draft.IsWholeVenueByRule);
        Assert.AreEqual(wholeVenue ? null : "Party room 1", draft.ToBooking().Room);
        Assert.AreEqual(type, draft.ToBooking().PartyType);
    }

    [TestMethod]
    public void MoveTo_ARoomWithTheSameNameChosenThere_IsAPersonsChoice()
    {
        PartyBooking saved = Saved();
        (saved.HireKind, saved.Room, saved.RoomSource) = (PrivateHireKind.PlayOnly, "Party Room 2", PartyRoomSource.Automatic);
        PartyDraft draft = PartyDraft.From(saved);
        draft.MoveTo(saved.LocationId + 1);

        draft.ChooseRoom("Party Room 2");

        PartyBooking booking = draft.Onto(saved, PartyPart.When | PartyPart.Room).ToBooking();
        Assert.AreEqual(("Party Room 2", PartyRoomSource.Person), (booking.Room, booking.RoomSource));

        draft.MoveTo(saved.LocationId);
        Assert.AreEqual(PartyRoomSource.Automatic, draft.ToBooking().RoomSource);
    }

    [TestMethod]
    public void Onto_ClearingAHiresAllergies_OnlySavesFromTheCardTheyAreOn()
    {
        PartyBooking saved = Saved();
        (saved.HireKind, saved.AllergyNotes) = (PrivateHireKind.PlayOnly, "Nuts");
        PartyDraft draft = PartyDraft.From(saved);

        draft.Allergies = null;

        Assert.IsTrue(draft.IsDirty);
        Assert.IsNull(draft.Onto(saved, PartyPart.Allergies | PartyPart.Notes).ToBooking().AllergyNotes);
        Assert.AreEqual("Nuts", draft.Onto(saved, PartyPart.Contact).ToBooking().AllergyNotes, "Another card's save leaves them.");
    }

    [TestMethod]
    [DataRow(null, "Nuts")]
    [DataRow(PrivateHireKind.PlayOnly, "Nuts")]
    [DataRow(PrivateHireKind.PlayOnly, null)]
    public void Onto_AllergiesNobodyTouchedOnTheForm_KeepWhatSomeoneElseAdded(PrivateHireKind? hire, string? before)
    {
        PartyBooking opened = Saved(), latest = Saved();
        (opened.HireKind, latest.HireKind) = (hire, hire);
        (opened.AllergyNotes, latest.AllergyNotes) = (before, "Nuts; Egg");
        PartyDraft draft = PartyDraft.From(opened);
        draft.Notes = "Ring the bell";

        Assert.AreEqual("Nuts; Egg", draft.Onto(latest, PartyPart.Allergies | PartyPart.Notes).ToBooking().AllergyNotes);

        if (before is null)
        {
            return;
        }

        draft.Allergies = null;
        PartyDraft cleared = draft.Onto(latest, PartyPart.Allergies | PartyPart.Notes);
        Assert.IsNull(cleared.ToBooking().AllergyNotes);
        Assert.IsNull(cleared.Onto(latest, PartyPart.Allergies | PartyPart.Contact).ToBooking().AllergyNotes, "Still cleared after a missing phone number is filled in.");
    }

    [TestMethod]
    [DataRow(null, "Egg", "Nuts", "Egg")]
    [DataRow("Milk", null, "Milk, nuts", "cleared")]
    [DataRow(null, "Egg", null, null)]
    [DataRow(null, null, "Nuts", null)]
    [DataRow(null, "Nuts", "Nuts", null)]
    public void ChangesMissed_WhenTwoPeopleChangedTheAllergies_IsSaidOnce(string? opened, string? latest, string? typed, string? says)
    {
        PartyBooking saved = Saved(), now = Saved();
        (saved.HireKind, now.HireKind) = (PrivateHireKind.PlayOnly, PrivateHireKind.PlayOnly);
        (saved.AllergyNotes, now.AllergyNotes) = (opened, latest);
        PartyDraft draft = PartyDraft.From(saved);
        draft.Allergies = typed;

        string? missed = draft.ChangesMissed(now, PartyPart.Allergies | PartyPart.Notes, null).SingleOrDefault()?.Text;

        if (says is null)
        {
            Assert.IsNull(missed);
            return;
        }

        Assert.Contains(says, missed!);
        Assert.IsEmpty(draft.ChangesMissed(now, PartyPart.Allergies | PartyPart.Notes, null), "Saving again is a choice.");
        Assert.AreEqual(typed, draft.Onto(now, PartyPart.Allergies | PartyPart.Notes).ToBooking().AllergyNotes);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(-1, true)]
    public void ChangesMissed_OnceTheParentHasConfirmed_LeavesItToTheSave(int minutesAfterOpening, bool warns)
    {
        DateTime opened = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
        PartyBooking saved = Saved(), latest = Saved();
        saved.UpdateDate = opened;
        // Staff can have changed the party after the parent did, taking a deposit say.
        (latest.AllergyNotes, latest.UpdateDate, latest.UpdateByUserId) = ("Egg", opened.AddMinutes(5), "someone-else");
        PartyDraft draft = PartyDraft.From(saved);
        draft.Allergies = "Nuts";

        IReadOnlyList<PartyChangeMissed> missed = draft.ChangesMissed(latest, PartyPart.Allergies, opened.AddMinutes(minutesAfterOpening));

        Assert.AreEqual(warns, missed.Count > 0, "Once they have, the save says to reload; saving again never works.");
    }

    [TestMethod]
    public void AllergiesTypedOnAParty_StayWhenItBecomesAHire()
    {
        PartyDraft draft = NewDraft();
        draft.Allergies = "Nuts";

        draft.HireKind = PrivateHireKind.PlayOnly;

        Assert.AreEqual("Nuts", draft.ToBooking().AllergyNotes);
    }

    [TestMethod]
    public void TakesWholeVenue_CanBeAskedBeforeThereIsADate() =>
        Assert.IsFalse(PartyDraft.New(1, null, null, null).TakesWholeVenue);

    [TestMethod]
    public void Onto_KeepsARoomSetSinceTheFormWasOpened_UnlessOneWasChosenOnIt()
    {
        PartyBooking opened = Saved();
        PartyDraft untouched = PartyDraft.From(opened);
        PartyDraft chosen = PartyDraft.From(opened);
        chosen.Room = "Party Room 1";
        PartyBooking latest = Saved();
        (latest.Room, latest.RoomSource) = ("Party Room 2", PartyRoomSource.Automatic);

        PartyBooking kept = untouched.Onto(latest, PartyPart.Room).ToBooking();
        PartyBooking changed = chosen.Onto(latest, PartyPart.Room).ToBooking();

        Assert.AreEqual("Party Room 2", kept.Room);
        Assert.AreEqual(PartyRoomSource.Automatic, kept.RoomSource);
        Assert.AreEqual("Party Room 1", changed.Room);
        Assert.AreEqual(PartyRoomSource.Person, changed.RoomSource);
    }
}
