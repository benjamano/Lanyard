using Lanyard.Application.Services.Features;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyPageService(IDbContextFactory<ApplicationDbContext> factory, TimeProvider timeProvider, ILogger<PartyPageService> logger) : IPartyPageService
{
    private const string NoAccess = "You can only manage parties at your own location.";
    private const string SwitchedOff = "Party pages aren't switched on at this location.";

    private DateTime NowUtc => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<bool> IsOnAsync(int locationId)
    {
        await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();

        return await IsOnAsync(ctx, locationId);
    }

    internal static async Task<bool> IsOnAsync(ApplicationDbContext ctx, int locationId) =>
        await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.PartyPages)
        && await CompanyFeatureQueries.IsEnabledForLocationAsync(ctx, locationId, CompanyFeature.Parties);

    public async Task<Result<PartyLinkView?>> GetLinkAsync(LocationScope scope, Guid bookingId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyBooking? booking, string? refusal) = await FindAsync(ctx, scope, bookingId);

            if (booking is null)
            {
                return Result<PartyLinkView?>.Fail(refusal!);
            }

            PartyParentLink? link = await LinkAsync(ctx, bookingId);

            return Result<PartyLinkView?>.Ok(link is null ? null : await DescribeAsync(ctx, booking, link));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the parent page link for party {PartyBookingId}", bookingId);

            return Result<PartyLinkView?>.Fail($"Failed to load the parent page: {ex.Message}");
        }
    }

    public async Task<Result<PartyLinkView>> SendLinkAsync(LocationScope scope, Guid bookingId, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyBooking? booking, string? refusal) = await FindAsync(ctx, scope, bookingId);

            if (booking is null)
            {
                return Result<PartyLinkView>.Fail(refusal!);
            }

            if (booking.IsPrivateHire || booking.Status == PartyBookingStatus.Cancelled)
            {
                return Result<PartyLinkView>.Fail(booking.IsPrivateHire ? "A private hire has no parent page." : "This party is cancelled.");
            }

            if (NowUtc >= PartyPageRules.LinksEndUtc(booking.EndUtc))
            {
                return Result<PartyLinkView>.Fail("This party has finished, so its page is closed.");
            }

            PartyParentLink? link = await LinkAsync(ctx, bookingId);

            if (link is null)
            {
                link = await NewLinkAsync(ctx, booking);
                ctx.PartyParentLinks.Add(link);
            }

            link.SentUtc = NowUtc;
            link.SentByUserId = actingUserId;
            await ctx.SaveChangesAsync();

            logger.LogInformation("User {UserId} sent the parent page link for party {PartyBookingId}", actingUserId, bookingId);

            return Result<PartyLinkView>.Ok(await DescribeAsync(ctx, booking, link));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to make the parent page link for party {PartyBookingId}", bookingId);

            return Result<PartyLinkView>.Fail($"Failed to make the link: {ex.Message}");
        }
    }

    public async Task<Result<bool>> TurnOffAsync(LocationScope scope, Guid bookingId, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyBooking? booking, string? refusal) = await FindAsync(ctx, scope, bookingId, needsSwitch: false);

            if (booking is null)
            {
                return Result<bool>.Fail(refusal!);
            }

            if (await LinkAsync(ctx, bookingId) is PartyParentLink link)
            {
                link.IsActive = false;
                link.TurnedOffUtc = NowUtc;
                link.TurnedOffByUserId = actingUserId;
                await ctx.SaveChangesAsync();

                logger.LogInformation("User {UserId} turned off the parent page link for party {PartyBookingId}", actingUserId, bookingId);
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to turn off the parent page link for party {PartyBookingId}", bookingId);

            return Result<bool>.Fail($"Failed to turn off the link: {ex.Message}");
        }
    }

    public async Task<Result<ParentPartyPage>> GetPreviewAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<ParentPartyPage>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyPageVenue? venue, PartyLocationSettings? settings) = await VenueAsync(ctx, locationId);

            if (venue is null)
            {
                return Result<ParentPartyPage>.Fail("That location doesn't exist or has been closed.");
            }

            PartyLocationSettings timings = settings ?? new PartyLocationSettings { LocationId = locationId };
            int days = timings.ParentChangesDaysBefore;
            DateTime start = RotaTime.ToUtc(RotaTime.Today(NowUtc).AddDays(days + 7), new TimeOnly(12, 0));

            return Result<ParentPartyPage>.Ok(new ParentPartyPage(
                venue, "Sam", start, start.AddMinutes(timings.DefaultLengthMinutes),
                timings.LaserTagOffsetMinutes is int laser ? start.AddMinutes(laser) : null,
                timings.EatTimeOffsetMinutes is int eat ? start.AddMinutes(eat) : null,
                12, 8, IsConfirmed: false, AllergiesGiven: false, PartyPageRules.ChangesCloseUtc(start, days), IsLocked: false, InviteToken: string.Empty));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the parent page preview for location {LocationId}", locationId);

            return Result<ParentPartyPage>.Fail($"Failed to load the preview: {ex.Message}");
        }
    }

    /// <summary>An open location as its public pages describe it. No venue when it's closed.</summary>
    internal static async Task<(PartyPageVenue? Venue, PartyLocationSettings? Settings)> VenueAsync(ApplicationDbContext ctx, int locationId)
    {
        Location? location = await ctx.Locations
            .AsNoTracking()
            .TagWith("The open location a party page is for, with its company's name and colour")
            .TagWithCallSite()
            .Include(x => x.Company)
            .FirstOrDefaultAsync(x => x.Id == locationId && x.IsActive && x.Company!.IsActive);

        if (location is null)
        {
            return (null, null);
        }

        PartyLocationSettings? settings = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("What a location's party pages say: phone, address and when changes close")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId);

        return (new PartyPageVenue(location.GetDisplayName(), settings?.VenuePhone, settings?.VenueAddress, location.Company!.ThemeColorHex), settings);
    }

    // A new link carries on from the last one, so turning it off and sending another doesn't lose what
    // the parent has already confirmed.
    private static async Task<PartyParentLink> NewLinkAsync(ApplicationDbContext ctx, PartyBooking booking)
    {
        PartyParentLink? last = await ctx.PartyParentLinks
            .AsNoTracking()
            .TagWith("A party's last parent page link that was turned off, to carry its answers over to a new one")
            .TagWithCallSite()
            .Where(x => x.PartyBookingId == booking.Id && !x.IsActive)
            .OrderByDescending(x => x.TurnedOffUtc)
            .FirstOrDefaultAsync();

        return new PartyParentLink
        {
            Id = Guid.NewGuid(),
            CompanyId = booking.CompanyId,
            PartyBookingId = booking.Id,
            ParentToken = PartyPageRules.NewToken(),
            InviteToken = PartyPageRules.NewToken(),
            ConfirmedUtc = last?.ConfirmedUtc,
            BookedChildren = last?.BookedChildren,
            BookedAdults = last?.BookedAdults,
            ConfirmedChildren = last?.ConfirmedChildren,
            ConfirmedAdults = last?.ConfirmedAdults,
            AllergyNotes = last?.AllergyNotes,
            AllergiesGiven = last?.AllergiesGiven == true,
            AllergyConsentUtc = last?.AllergyConsentUtc
        };
    }

    private static async Task<(PartyBooking? Booking, string? Refusal)> FindAsync(ApplicationDbContext ctx, LocationScope scope, Guid bookingId, bool needsSwitch = true)
    {
        PartyBooking? booking = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("The party a parent page link is for")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == bookingId);

        return booking is null ? (null, "Party not found.")
            : !SchedulingAccess.CanManageLocation(scope, booking.LocationId) ? (null, NoAccess)
            : needsSwitch && !await IsOnAsync(ctx, booking.LocationId) ? (null, SwitchedOff)
            : (booking, null);
    }

    private static Task<PartyParentLink?> LinkAsync(ApplicationDbContext ctx, Guid bookingId) =>
        ctx.PartyParentLinks
            .TagWith("A party's working parent page link")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.PartyBookingId == bookingId && x.IsActive);

    private async Task<PartyLinkView> DescribeAsync(ApplicationDbContext ctx, PartyBooking booking, PartyParentLink link)
    {
        UserProfile? sender = await ctx.Users
            .AsNoTracking()
            .TagWith("Who last sent a party's parent page link")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == link.SentByUserId);

        int? days = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("How long before a party its parent can still change their answers")
            .TagWithCallSite()
            .Where(x => x.LocationId == booking.LocationId)
            .Select(x => (int?)x.ParentChangesDaysBefore)
            .FirstOrDefaultAsync();
        DateTime closes = PartyPageRules.ChangesCloseUtc(booking.StartUtc, days ?? new PartyLocationSettings { LocationId = booking.LocationId }.ParentChangesDaysBefore);

        return new PartyLinkView(
            link.ParentToken, link.InviteToken, booking.Status == PartyBookingStatus.Booked && NowUtc < PartyPageRules.LinksEndUtc(booking.EndUtc),
            link.SentUtc, sender?.GetName(), link.ConfirmedUtc, closes, NowUtc >= closes, link.ConfirmedChildren, link.ConfirmedAdults, link.BookedChildren, link.BookedAdults,
            link.AllergyNotes, link.AllergiesGiven);
    }
}
