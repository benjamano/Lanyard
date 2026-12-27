using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// A kiosk's Party day widget says that a party has allergies, never what they are, and names nobody
// unless it's asked to. It does neither unless the kiosk is set to the widget's location. Compares pictures the way WhatsOnNamesScenario does.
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

        await ShowDashboardAsync(clientId, new PartyDayWidget { LocationId = locationId, ShowNames = true, ShowAllergies = true, GridW = 12, GridH = 6 });
        using DesktopScreenshot unassigned = await SeeCardAsync("Names and allergies are on, but the kiosk has no location, so it shows neither");

        await ChangeAsync(async db =>
        {
            PartyBooking party = await db.PartyBookings.SingleAsync();
            party.ChildName = "Bartholomew Featherstonehaugh";
            party.AllergyNotes = null;
            (await db.Clients.SingleAsync(x => x.Id == clientId)).LocationId = await db.Locations.Where(x => x.Id != locationId && x.IsActive).Select(x => x.Id).FirstAsync();
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot elsewhere = await SeeCardAsync("Another child, no allergies, and the kiosk is at another location, which looks no different");
        AssertSame(unassigned, elsewhere, "Changing the child and their allergies");

        await ChangeAsync(async db =>
        {
            (await db.PartyBookings.SingleAsync()).AllergyNotes = "Nuts";
            (await db.Clients.SingleAsync(x => x.Id == clientId)).LocationId = locationId;
            (await db.DashboardWidgets.OfType<PartyDayWidget>().SingleAsync()).ShowNames = false;
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot allergies = await SeeCardAsync("The kiosk is at the party's location, so it says there are allergies. Names are off");
        Assert.IsTrue(allergies.ShareDifferentFrom(elsewhere) > 0.00005, "The kiosk is at the party's location, but nothing says there are allergies.");

        await ChangeAsync(async db =>
        {
            PartyBooking party = await db.PartyBookings.SingleAsync();
            party.ChildName = "Ava Smith";
            party.ChildAgeTurning = 11;
            party.AllergyNotes = "Severe egg and dairy allergy, carries an EpiPen";
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot changed = await SeeCardAsync("Another child with other allergies, which looks no different");
        AssertSame(allergies, changed, "Changing the child and what the allergies are");

        await ChangeAsync(async db => (await db.DashboardWidgets.OfType<PartyDayWidget>().SingleAsync()).ShowNames = true);
        await RestartAsync(kiosk, clientId);
        using DesktopScreenshot named = await SeeCardAsync("Names are on too, so the child is named");
        Assert.IsTrue(named.ShareDifferentFrom(changed) > 0.00005, "Switching names on changed nothing on the screen.");
    });

    private static void AssertSame(DesktopScreenshot before, DesktopScreenshot after, string what)
    {
        double different = after.ShareDifferentFrom(before);
        Assert.IsTrue(different < 0.00001, $"{what} changed {different * 100:0.000}% of the screen, so something about them is showing.");
    }
}
