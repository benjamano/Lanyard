using Lanyard.Application.Services;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Lanyard.Tests.VirtualKiosk;

// Whose party it is stays off the What's on today card, even with names allowed on screens. The
// harness can't read words, so this changes who the party is for and looks for any difference at all
// on the screen, then moves the party to another room to show a difference would have been seen.
// Last, names are switched on for the widget, which is the one way they get there.
[TestClass]
[TestCategory(Category)]
public class WhatsOnNamesScenario : VirtualKioskScenario
{
    [TestMethod(DisplayName = "Keeps children's names off What's on today until they're switched on")]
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
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot moved = await SeeCardAsync("Moved to another room, which does show");

        double added = moved.ShareDifferentFrom(renamed);
        Assert.IsTrue(added > 0.00005, "Moving the party changed nothing on the screen, so the card may never have been showing.");

        await ChangeAsync(async db =>
        {
            (await db.DashboardWidgets.OfType<WhatsOnTodayWidget>().SingleAsync()).ShowNames = true;
            (await db.Clients.SingleAsync(x => x.Id == clientId)).LocationId = locationId;
        });
        await RestartAsync(kiosk, clientId);
        using DesktopScreenshot named = await SeeCardAsync("Staff-only screen: show names is on, so the child is named, with no age or booker");

        Assert.IsTrue(named.ShareDifferentFrom(moved) > 0.00005, "Switching names on changed nothing on the screen.");
    });

    [TestMethod(DisplayName = "Shows customers only the announcements marked for them")]
    public Task Announcements() => RunAsync(async () =>
    {
        KioskProcess kiosk = StartKiosk();
        Guid clientId = await PairAsync(kiosk);
        int locationId = ApplicationDbContext.SeedIpswichLocationId;
        Guid meeting = Guid.NewGuid();

        await ChangeAsync(async db =>
        {
            int companyId = await db.Locations.Where(x => x.Id == locationId).Select(x => x.CompanyId).SingleAsync();
            // Older than a week, so the age shown beside it is a date and can't change between pictures.
            db.Add(new Announcement { Id = Guid.NewGuid(), CompanyId = companyId, LocationId = locationId, Title = "Open late on Friday", Body = "The arena is open until 21:00.", ShowOnCustomerScreens = true, IsActive = true, CreateDate = DateTime.UtcNow.AddDays(-10) });
        });

        await ShowDashboardAsync(clientId, new AnnouncementsWidget { LocationId = locationId, GridW = 12, GridH = 6 });
        using DesktopScreenshot first = await SeeCardAsync("The announcement marked for customer screens");

        await ChangeAsync(async db =>
        {
            int companyId = await db.Locations.Where(x => x.Id == locationId).Select(x => x.CompanyId).SingleAsync();
            db.Add(new Announcement { Id = meeting, CompanyId = companyId, LocationId = locationId, Title = "Staff meeting on Monday", Body = "In the office at 09:00.", IsActive = true, CreateDate = DateTime.UtcNow.AddDays(-9) });
        });
        kiosk = await RestartAsync(kiosk, clientId);
        using DesktopScreenshot posted = await SeeCardAsync("A staff announcement was posted, and the screen looks no different");

        double changed = posted.ShareDifferentFrom(first);
        Assert.IsTrue(changed < 0.00001, $"Posting a staff announcement changed {changed * 100:0.000}% of the screen, so something about it is showing.");

        await ChangeAsync(async db => (await db.Announcements.SingleAsync(x => x.Id == meeting)).ShowOnCustomerScreens = true);
        await RestartAsync(kiosk, clientId);
        using DesktopScreenshot marked = await SeeCardAsync("The same announcement with Show on customer screens on");

        Assert.IsTrue(marked.ShareDifferentFrom(posted) > 0.00005, "Marking the announcement changed nothing, so the card may never have been showing.");
    });

    private async Task ChangeAsync(Func<ApplicationDbContext, Task> change)
    {
        await using ApplicationDbContext db = await Server.OpenDatabaseAsync();
        await change(db);
        await db.SaveChangesAsync();
    }

    // The card looks again every five minutes; a kiosk that has just started looks straight away.
    private async Task<KioskProcess> RestartAsync(KioskProcess kiosk, Guid clientId)
    {
        await kiosk.KillAsync();
        await WaitUntilAsync("the server to notice the kiosk has gone", TimeSpan.FromSeconds(60), async () =>
            !(await Server.AsAdminAsync(services => services.GetRequiredService<IClientService>().IsClientConnectedAsync(clientId))).Data);
        KioskProcess next = StartKiosk();
        await WaitUntilConnectedAsync(clientId);

        return next;
    }

    // Up, with nothing in front of it, and still the same a few seconds later. The caller disposes it.
    private async Task<DesktopScreenshot> SeeCardAsync(string caption)
    {
        DesktopScreenshot last = Desktop.TakeScreenshot();
        DateTime? sameSince = null;

        await WaitUntilAsync($"\"{caption}\"", TimeSpan.FromSeconds(90), async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            DesktopScreenshot next = Desktop.TakeScreenshot();
            bool same = next.ShareDifferentFrom(last) == 0 && HasTheCardOn(next) && Desktop.InFrontOf(KioskProfile.ClientProcessName) is null;
            last.Dispose();
            last = next;
            sameSince = same ? sameSince ?? DateTime.UtcNow : null;

            return DateTime.UtcNow - sameSince > TimeSpan.FromSeconds(5);
        });

        KeepPicture(last, caption);

        return last;
    }

    // Mostly white with a little of something on it. Before the page has loaded it is all one colour.
    private static bool HasTheCardOn(DesktopScreenshot screen) => screen.ShareOf(SKColors.White) is > 0.5 and < 0.998;
}
