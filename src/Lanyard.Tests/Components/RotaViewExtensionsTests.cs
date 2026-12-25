using Lanyard.App.Components.Rota;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Tests.Components;

[TestClass]
public class RotaViewExtensionsTests
{
    private static readonly DateOnly Monday = new(2027, 1, 4);
    private static readonly DateOnly Saturday = new(2027, 1, 9);

    private static RotaStaffRow Row(string first, string last, bool working = true, bool removed = false, TimeOffStatus? timeOff = null, int cannotUntil = 0)
    {
        UserProfile user = new() { Id = $"{first}-{last}", FirstName = first, LastName = last };
        List<Shift> shifts = working
            ? [new Shift
            {
                Id = Guid.NewGuid(),
                LocationId = 1,
                UserId = user.Id,
                StartUtc = RotaTime.ToUtc(Saturday, new TimeOnly(10, 0)),
                EndUtc = RotaTime.ToUtc(Saturday, new TimeOnly(16, 0)),
                IsActive = !removed,
                RemovalPending = removed,
                CreateByUserId = "manager"
            }]
            : [];

        return new RotaStaffRow(user, null, shifts, [], [], true)
        {
            TimeOff = timeOff is TimeOffStatus status
                ? [new TimeOffRequest { UserId = user.Id, TimeOffTypeId = Guid.Empty, LocationId = 1, StartDate = Saturday, EndDate = Saturday, Status = status }]
                : [],
            Availability = cannotUntil > 0
                ? [new StaffAvailability { UserId = user.Id, CompanyId = 1, DayOfWeek = DayOfWeek.Saturday, Kind = AvailabilityKind.Unavailable, StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(cannotUntil, 0) }]
                : []
        };
    }

    private static RotaRangeView View(params RotaStaffRow[] rows) => new(1, 1, "Riverside", Monday, Monday.AddDays(6), [.. rows], [], 0, 0);

    [TestMethod]
    public void WarningsFor_SomeoneOnWhoAskedForTheDayOffOrCannotWork()
    {
        RotaRangeView view = View(Row("Tom", "Hughes", timeOff: TimeOffStatus.Pending), Row("Amy", "Lee", cannotUntil: 13));

        CollectionAssert.AreEqual(
            new[] { ("Tom Hughes", "Has asked for this day off."), ("Amy Lee", "Has said they can't work 09:00–13:00.") },
            view.WarningsFor(Monday, [Saturday]));
        Assert.AreEqual(2, view.WarningsFor(Monday, [.. view.Days()]).Count);
        Assert.AreEqual(0, view.WarningsFor(Monday, [Monday]).Count);
    }

    [TestMethod]
    public void WarningsFor_NobodyWhoIsntOnOrIsFreeByThen()
    {
        RotaRangeView view = View(
            Row("Tom", "Hughes", working: false, timeOff: TimeOffStatus.Pending),
            Row("Amy", "Lee", removed: true, cannotUntil: 13),
            Row("Sam", "Wright", cannotUntil: 10));

        Assert.AreEqual(0, view.WarningsFor(Monday, [Saturday]).Count);
    }

    [TestMethod]
    public void FitName_TellsApartPeopleWhoShareAnInitial()
    {
        RotaRangeView view = View(Row("Bethany", "Sinclair"), Row("Bethany", "Smithson"), Row("Reginald", "Fortescue"), Row("Al", "Day"));
        string[] names = [.. view.Rows.Select(x => x.FitName(view.ShortNames()[x.User.Id], 12))];

        CollectionAssert.AreEqual(new[] { "Bethany Si", "Bethany Sm", "Reginald F", "Al Day" }, names);
    }
}
