using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.VirtualKiosk;

// Whose party it is stays off the What's on today card, even with names allowed on screens. The
// harness can't read words, so this changes who the party is for and looks for any difference at all
// on the screen, then moves the party to another room to show a difference would have been seen.
[TestClass]
[TestCategory(Category)]
public class WhatsOnNamesScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Keeps children's names off What's on today")]
    public Task Names() => RunAsync(async () =>
    {
        // The card only lists today's parties, so the day mustn't change between the pictures.
        if (RotaTime.LocalDate(DateTime.UtcNow.AddMinutes(-2)) != RotaTime.LocalDate(DateTime.UtcNow.AddMinutes(10)))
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
                PartyType = "Play + Laser",
                Room = "Party room 1",
                ExpectedChildren = 12,
                StartUtc = DateTime.UtcNow.AddMinutes(-1),
                EndUtc = DateTime.UtcNow.AddHours(4),
                CreateDate = DateTime.UtcNow
            });
        });

        await ShowDashboardAsync(clientId, new WhatsOnTodayWidget { LocationId = locationId, GridW = 12, GridH = 6 });
        using DesktopScreenshot first = await SeeCardAsync("The party's time, type and room, with nobody named");

        await ChangeAsync(async db =>
        {
            PartyBooking party = await db.PartyBookings.SingleAsync();
            party.ChildName = "Bartholomew Featherstonehaugh";
            party.ChildAgeTurning = 11;
            party.ContactName = "Wilhelmina Featherstonehaugh";
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot renamed = await SeeCardAsync("The same party for somebody else, which looks no different");

        double changed = renamed.ShareDifferentFrom(first);
        Assert.IsTrue(changed < 0.00001, $"Changing whose party it is changed {changed * 100:0.000}% of the screen, so something about them is showing.");

        await ChangeAsync(async db => (await db.PartyBookings.SingleAsync()).Room = "Function room");
        await RestartAsync(kiosk, clientId);
        using DesktopScreenshot moved = await SeeCardAsync("Moved to another room, which does show");

        double added = moved.ShareDifferentFrom(renamed);
        Assert.IsTrue(added > 0.00005, "Moving the party changed nothing on the screen, so the card may never have been showing.");
    });
}
