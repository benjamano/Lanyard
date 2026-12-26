using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// A kiosk's Party day widget says that a party has allergies, never what they are, and names nobody
// unless it's asked to. Compares pictures the way WhatsOnNamesScenario does.
[TestClass]
[TestCategory(Category)]
public class PartyDayWidgetScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Shows Party day without names or what the allergies are")]
    public Task PartyDay() => RunAsync(async () =>
    {
        DateTime start = DateTime.UtcNow.AddMinutes(60);

        // Today's parties only, so the day mustn't change before the last picture or before the party.
        if (RotaTime.LocalDate(DateTime.UtcNow.AddMinutes(-2)) != RotaTime.LocalDate(start))
        {
            Assert.Inconclusive("Too close to midnight to compare pictures of today's parties.");
        }

        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        int locationId = ApplicationDbContext.SeedIpswichLocationId;

        await ChangeAsync(async db =>
        {
            Company company = await db.Companies.SingleAsync(x => x.Locations.Any(l => l.Id == locationId));
            company.ShowPartyNamesOnScreens = true;

            db.Add(new PartyBooking
            {
                Id = Guid.NewGuid(),
                CompanyId = company.Id,
                LocationId = locationId,
                ChildName = "Ava Smith",
                ChildAgeTurning = 7,
                ContactName = "Sam Smith",
                Room = "Party room 1",
                ExpectedChildren = 12,
                AllergyNotes = "Nuts",
                StartUtc = start,
                EndUtc = start.AddHours(2),
                CreateDate = DateTime.UtcNow
            });
        });

        await ShowDashboardAsync(clientId, new PartyDayWidget { LocationId = locationId, ShowAllergies = true, GridW = 12, GridH = 6 });
        using DesktopScreenshot first = await SeeCardAsync("What happens next at the party, and that it has allergies");

        await ChangeAsync(async db =>
        {
            PartyBooking party = await db.PartyBookings.SingleAsync();
            party.ChildName = "Bartholomew Featherstonehaugh";
            party.ChildAgeTurning = 11;
            party.AllergyNotes = "Severe egg and dairy allergy, carries an EpiPen";
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot changed = await SeeCardAsync("Another child with other allergies, which looks no different");

        double different = changed.ShareDifferentFrom(first);
        Assert.IsTrue(different < 0.00001, $"Changing the child and their allergies changed {different * 100:0.000}% of the screen, so something about them is showing.");

        await ChangeAsync(async db => (await db.PartyBookings.SingleAsync()).AllergyNotes = null);
        await RestartAsync(kiosk, clientId);
        using DesktopScreenshot none = await SeeCardAsync("No allergies, so the word has gone");

        Assert.IsTrue(none.ShareDifferentFrom(changed) > 0.00005, "Taking the allergies off changed nothing, so the screen may never have said there were any.");
    });
}
