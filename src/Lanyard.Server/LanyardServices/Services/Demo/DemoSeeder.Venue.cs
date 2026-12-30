using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;

namespace Lanyard.Application.Services.Demo;

// The demo venue's parties and checklists. Both follow the rota, so they are seeded after it: a
// party is only hosted by someone who is in, and a checklist is ticked by someone who was.
public sealed partial class DemoSeeder
{
    private const string PartyRoom1 = "Party room 1";
    private const string PartyRoom2 = "Party room 2";

    private const int ChecklistHistoryDays = 14;

    // Made-up families. The phone numbers added to them are from the range Ofcom keeps for fiction.
    private static readonly (string Child, int Age, string Contact)[] Families =
    [
        ("Ava", 7, "Hannah Reid"), ("Noah", 9, "Mark Ellis"), ("Isla", 6, "Priya Shah"), ("Leo", 10, "Claire Dunn"),
        ("Maya", 8, "Tom Okafor"), ("Oscar", 7, "Beth Lawson"), ("Freya", 11, "Dan Pearce"), ("Theo", 8, "Kasia Nowak"),
        ("Ruby", 9, "Jo Whitfield"), ("Arjun", 10, "Meera Patel"), ("Poppy", 6, "Lucy Grant"),
        ("Ethan", 8, "Karen Bright"), ("Zara", 7, "Imran Malik"), ("Finn", 9, "Steph Doyle"), ("Lily", 5, "Rob Haines"),
        ("Kofi", 10, "Ama Mensah"), ("Grace", 8, "Helen Foster"), ("Max", 6, "Pete Rowe"), ("Elsie", 7, "Nina Walsh"),
        ("Yusuf", 9, "Leila Aziz"), ("Daisy", 6, "Gemma Cole"), ("Harry", 11, "Simon Tate"), ("Aisha", 8, "Farah Khan"),
    ];

    private static readonly string[] PartyAllergies =
    [
        "One nut allergy.",
        "One child is coeliac: gluten-free meal, please.",
        "Two children can't have dairy.",
    ];

    // The same weeks as the rota: the nine behind give Insights parties to count, and the three
    // from this week on fill the Parties pages and Home.
    private void SeedParties(ApplicationDbContext ctx, int companyId, Dictionary<string, Location> locations)
    {
        Location riverside = locations[Riverside];
        Location harbourside = locations[Harbourside];

        // Every Riverside party has a laser tag game; Harbourside has no arena.
        ctx.PartyLocationSettings.AddRange(
            new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = riverside.Id, DefaultLengthMinutes = 120, EatTimeOffsetMinutes = 75, LaserTagOffsetMinutes = 30, AutoRoomEnabled = true, AutoRoomSinceUtc = Now, UpdateDate = Now },
            new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = harbourside.Id, DefaultLengthMinutes = 120, EatTimeOffsetMinutes = 75, UpdateDate = Now });

        List<PartyRoom> rooms =
        [
            .. new[] { (riverside, PartyRoom1), (riverside, PartyRoom2), (riverside, "Party room 3"), (riverside, "Café tables"), (harbourside, "Function room") }
                .Select((x, i) => new PartyRoom { Id = Guid.NewGuid(), LocationId = x.Item1.Id, Name = x.Item2, SortOrder = i, CreateDate = Now })
        ];
        ctx.PartyRooms.AddRange(rooms);

        // Set at Riverside only, so the Booking import page shows both.
        List<Guid> places = [.. rooms.Where(x => x.LocationId == riverside.Id).Select(x => x.Id)];
        ctx.PartyRoomRules.AddRange(
            new PartyRoomRule { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = riverside.Id, SortOrder = 0, AnyPrivateHire = true, WholeVenue = true, UpdateDate = Now },
            new PartyRoomRule { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = riverside.Id, SortOrder = 1, Words = "laser", RoomIds = [places[1], places[0]], FromMinutes = 25, UpdateDate = Now },
            new PartyRoomRule { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = riverside.Id, SortOrder = 2, AllOthers = true, RoomIds = places, UpdateDate = Now });

        SeedPartyMenu(ctx, riverside);
        SeedPartyMenu(ctx, harbourside);

        DateOnly weekStart = RotaTime.GetWeekStart(RotaTime.Today(Now));
        List<Shift> rota = [.. ctx.Shifts.Local];
        List<PartyBooking> parties = [];
        int number = 0;

        for (int day = -63; day < 21; day++)
        {
            DateOnly date = weekStart.AddDays(day);

            foreach ((Location location, TimeOnly start, string room) in PartySlots(riverside, harbourside, date.DayOfWeek))
            {
                parties.Add(NewParty(rota, parties, companyId, location, date, start, room, number++));
            }
        }

        // One the family called off, and the arena hired out on the first Friday at least two days away.
        PartyBooking cancelled = NewParty(rota, parties, companyId, riverside, weekStart.AddDays(10), new(11, 0), PartyRoom2, number++);
        cancelled.Status = PartyBookingStatus.Cancelled;
        cancelled.Notes = "Cancelled by the family. Would like to rebook in the spring.";
        parties.Add(cancelled);

        DateOnly hireDate = Enumerable.Range(2, 7).Select(RotaTime.Today(Now).AddDays).First(x => x.DayOfWeek == DayOfWeek.Friday);
        PartyBooking hire = NewParty(rota, parties, companyId, riverside, hireDate, new(19, 0), PartyRoom2, number);
        hire.HireKind = PrivateHireKind.LaserTagAndPlay;
        hire.Room = null;
        hire.PartyType = string.Empty;
        hire.ChildName = string.Empty;
        hire.ChildAgeTurning = null;
        hire.ContactName = "Northgate Scouts";
        hire.ExpectedChildren = 28;
        hire.ExpectedAdults = 6;
        hire.EatTimeUtc = null;
        hire.LaserTagTimeUtc = null;
        hire.AllergyNotes = null;
        hire.Notes = "Exclusive use of the arena and play area.";
        hire.TotalPrice = 420m;
        hire.DepositAmount = 100m;
        parties.Add(hire);

        ctx.PartyBookings.AddRange(parties);
    }

    // Three on a Riverside Saturday, as the party hosts' chat says, and at least one every day so
    // Home always has a party on it.
    private static (Location Location, TimeOnly Start, string Room)[] PartySlots(Location riverside, Location harbourside, DayOfWeek day) => day switch
    {
        DayOfWeek.Saturday =>
        [
            (riverside, new(11, 0), PartyRoom1), (riverside, new(12, 30), PartyRoom2), (riverside, new(15, 0), PartyRoom1),
            (harbourside, new(12, 0), "Function room"), (harbourside, new(14, 30), "Function room"),
        ],
        DayOfWeek.Sunday => [(riverside, new(11, 0), PartyRoom1), (riverside, new(14, 0), PartyRoom2), (harbourside, new(12, 0), "Function room")],
        _ => [(riverside, new(15, 0), PartyRoom1)],
    };

    private PartyBooking NewParty(List<Shift> rota, List<PartyBooking> parties, int companyId, Location location, DateOnly date, TimeOnly start, string room, int number)
    {
        (string child, int age, string contact) = Families[number % Families.Length];
        bool laser = location.Name == Riverside;
        int children = 8 + (number * 5 % 11);
        DateTime startUtc = RotaTime.ToUtc(date, start);
        DateTime endUtc = startUtc.AddHours(2);

        // Booked about three weeks ahead, and never in the future.
        DateTime booked = startUtc.AddDays(-24) < Now.AddDays(-2) ? startUtc.AddDays(-24) : Now.AddDays(-2);
        bool soon = startUtc < Now.AddDays(10);

        return new PartyBooking
        {
            Id = Guid.NewGuid(),
            CompanyId = companyId,
            LocationId = location.Id,
            StartUtc = startUtc,
            EndUtc = endUtc,
            EatTimeUtc = startUtc.AddMinutes(75),
            LaserTagTimeUtc = laser ? startUtc.AddMinutes(30) : null,
            PartyType = laser ? "Laser tag + Play" : "Play",
            ChildName = child,
            ChildAgeTurning = age,
            ContactName = contact,
            ContactPhone = $"07700 900{100 + number:000}",
            ExpectedChildren = children,
            ExpectedAdults = 2 + (number % 5),
            Room = room,
            MenuType = number % 2 == 0 ? PartyMenuType.Hot : PartyMenuType.Cold,
            PartyHostUserId = HostFor(rota, parties, location, startUtc, endUtc),
            AllergyNotes = number % 3 == 0 ? PartyAllergies[number / 3 % PartyAllergies.Length] : null,
            Notes = number % 5 == 0 ? "Bringing their own cake." : null,
            TotalPrice = children * (laser ? 18.50m : 13.50m),
            DepositAmount = 50m,
            DepositPaidUtc = soon || number % 3 != 0 ? booked.AddDays(1) : null,
            BalancePaidUtc = startUtc < Now ? startUtc : null,
            Status = PartyBookingStatus.Booked,
            CreateDate = booked,
            CreateByUserId = DemoAccounts.ManagerUserId,
        };
    }

    // A party host who is in for the whole party and isn't hosting another at the time. Harbourside
    // has no party hosts, so a marshal does it there. Nobody free means the party has no host yet.
    private static string? HostFor(List<Shift> rota, List<PartyBooking> parties, Location location, DateTime startUtc, DateTime endUtc)
    {
        string position = location.Name == Riverside ? "Party host" : "Marshal";

        return OnShift(rota, location, startUtc, endUtc, position)
            .FirstOrDefault(userId => !parties.Any(x => x.PartyHostUserId == userId && x.StartUtc < endUtc && x.EndUtc > startUtc));
    }

    private static IEnumerable<string> OnShift(List<Shift> rota, Location location, DateTime fromUtc, DateTime toUtc, string? position)
    {
        HashSet<string>? holders = position is null ? null : [.. People.Where(p => p.Position == position).Select(p => p.Id)];

        return rota
            .Where(x => x.LocationId == location.Id && x.UserId is not null && x.StartUtc <= fromUtc && x.EndUtc >= toUtc)
            .Where(x => holders is null || holders.Contains(x.UserId!))
            .OrderBy(x => x.StartUtc)
            .ThenBy(x => x.UserId, StringComparer.Ordinal)
            .Select(x => x.UserId!);
    }

    // Enough for the food sheets to print something real.
    private void SeedPartyMenu(ApplicationDbContext ctx, Location location)
    {
        (PartyMenuItemKind Kind, string Name, string? Description, string? Allergens)[] menu =
        [
            (PartyMenuItemKind.HotMain, "Chicken nuggets", "with chips", "Contains: Gluten, Wheat"),
            (PartyMenuItemKind.HotMain, "Fish fingers", "with chips", "Contains: Fish, Gluten, Wheat"),
            (PartyMenuItemKind.HotMain, "Margherita pizza", "with chips", "Contains: Gluten, Milk, Wheat"),
            (PartyMenuItemKind.HotSide, "Peas", null, null),
            (PartyMenuItemKind.HotSide, "Baked beans", null, null),
            (PartyMenuItemKind.Sandwich, "Ham", null, "Contains: Gluten, Wheat"),
            (PartyMenuItemKind.Sandwich, "Cheese", null, "Contains: Gluten, Milk, Wheat"),
            (PartyMenuItemKind.ColdExtra, "Crisps", null, null),
            (PartyMenuItemKind.ColdExtra, "Jelly", null, null),
        ];

        for (int i = 0; i < menu.Length; i++)
        {
            ctx.PartyMenuItems.Add(new PartyMenuItem
            {
                Id = Guid.NewGuid(),
                LocationId = location.Id,
                Kind = menu[i].Kind,
                Name = menu[i].Name,
                Description = menu[i].Description,
                AllergenText = menu[i].Allergens,
                SortOrder = i,
                IsActive = true,
                CreateDate = Now.AddDays(-60),
            });
        }
    }

    // Two weeks of history, all done apart from Riverside's closing checks three days ago. Today is
    // left alone: the app starts the day's checklists itself. None is due before the evening, so
    // the demo doesn't spend the day showing a checklist as missed because nobody works there.
    private void SeedChecklists(ApplicationDbContext ctx, int companyId, Dictionary<string, Location> locations, Dictionary<string, StaffPosition> positions)
    {
        DateOnly today = RotaTime.Today(Now);
        List<Shift> rota = [.. ctx.Shifts.Local];
        List<ChecklistRun> runs = [];

        foreach (Location location in locations.Values)
        {
            Checklist opening = NewChecklist(companyId, location, "Opening checks", 0,
                ("Fire exits unlocked and clear", null), ("Lights, music and screens on", null), ("Toilets checked", null), ("Till float counted", "Add a note if it's out."));
            opening.Tasks[^1].Response = ChecklistResponse.TickWithNote;

            Checklist fridges = NewChecklist(companyId, location, "Café fridge temperatures", 1, ("Drinks fridge", null), ("Food fridge", null));
            fridges.StaffPositionId = positions["Café"].Id;
            fridges.DueRule = ChecklistDueRule.BeforeClosing;
            fridges.DueOffsetMinutes = 60;

            foreach (ChecklistTask task in fridges.Tasks)
            {
                task.Response = ChecklistResponse.Number;
                task.Unit = "°C";
                task.MinReading = 0m;
                task.MaxReading = 5m;
                task.ReadingAlert = ChecklistReadingAlert.AlertOnly;
            }

            Checklist closing = NewChecklist(companyId, location, "Closing checks", 2,
                ("Party rooms cleared", null), ("Café equipment off", null), ("Toilets checked", null), ("Till counted", null));
            closing.DueRule = ChecklistDueRule.BeforeClosing;

            List<LocationOpeningHours> hours = [.. ctx.LocationOpeningHours.Local.Where(x => x.LocationId == location.Id)];

            for (int ago = ChecklistHistoryDays; ago > 0; ago--)
            {
                DateOnly date = today.AddDays(-ago);
                TimeOnly closes = hours.Single(x => x.DayOfWeek == date.DayOfWeek).ClosesAt;

                runs.Add(NewRun(rota, opening, location, date, hours, new(9, 40), null));
                runs.Add(NewRun(rota, fridges, location, date, hours, new(12, 10), "Café"));

                bool forgotten = location.Name == Riverside && ago == 3;
                runs.Add(NewRun(rota, closing, location, date, hours, closes.AddMinutes(-25), null, ticks: forgotten ? 2 : closing.Tasks.Count));
            }

            ctx.Checklists.AddRange(opening, fridges, closing);
        }

        ctx.ChecklistRuns.AddRange(runs);
    }

    private Checklist NewChecklist(int companyId, Location location, string name, int sortOrder, params (string Title, string? Detail)[] tasks)
    {
        DateTime created = RotaTime.ToUtc(RotaTime.Today(Now).AddDays(-ChecklistHistoryDays), new(8, 0));

        Checklist checklist = new() { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = location.Id, Name = name, SortOrder = sortOrder, IsActive = true, CreateDate = created, CreateByUserId = DemoAccounts.ManagerUserId };

        checklist.Tasks.AddRange(tasks.Select((x, i) => new ChecklistTask { Id = Guid.NewGuid(), ChecklistId = checklist.Id, Title = x.Title, Detail = x.Detail, SortOrder = i, IsActive = true, CreateDate = created }));

        return checklist;
    }

    private static ChecklistRun NewRun(List<Shift> rota, Checklist checklist, Location location, DateOnly date, List<LocationOpeningHours> hours, TimeOnly tickedFrom, string? position, int? ticks = null)
    {
        DateTime startedUtc = RotaTime.ToUtc(date, tickedFrom);

        // Whoever was in and may tick it; the admin otherwise, who may tick anything.
        string userId = OnShift(rota, location, startedUtc, startedUtc, position).FirstOrDefault() ?? DemoAccounts.AdminUserId;

        ChecklistRun run = new()
        {
            Id = Guid.NewGuid(),
            CompanyId = checklist.CompanyId,
            LocationId = checklist.LocationId,
            ChecklistId = checklist.Id,
            VenueDate = date,
            Name = checklist.Name,
            DueUtc = ChecklistRules.DueUtc(checklist, date, new OpeningCalendar(hours, [])),
            CreateDate = startedUtc,
        };

        foreach (ChecklistTask task in checklist.Tasks)
        {
            ChecklistRunItem item = new()
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                TaskId = task.Id,
                Title = task.Title,
                Detail = task.Detail,
                Response = task.Response,
                Unit = task.Unit,
                MinReading = task.MinReading,
                MaxReading = task.MaxReading,
                ReadingAlert = task.ReadingAlert,
                SortOrder = task.SortOrder,
            };

            if (task.SortOrder < (ticks ?? checklist.Tasks.Count))
            {
                item.Completions.Add(new ChecklistCompletion
                {
                    Id = Guid.NewGuid(),
                    RunItemId = item.Id,
                    UserId = userId,
                    CompletedUtc = startedUtc.AddMinutes(task.SortOrder * 3),
                    Method = ChecklistCompletionMethod.Phone,
                    // Between 2.4 and 4.2, so inside the range.
                    Reading = task.Response == ChecklistResponse.Number ? 2.4m + ((date.DayNumber * 7 + task.SortOrder * 4) % 10 * 0.2m) : null,
                    IsActive = true,
                });
            }

            run.Items.Add(item);
        }

        return run;
    }
}
