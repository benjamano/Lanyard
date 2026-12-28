using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Parties;

public class PartyRequestService(IDbContextFactory<ApplicationDbContext> factory, TimeProvider timeProvider) : IPartyRequestService
{
    private const string NoAccess = "You can only manage parties at your own location.";

    public async Task<Result<PartyRequestView?>> GetAsync(LocationScope scope, Guid bookingId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyBookingRequest? request, string? error) = await LoadAsync(ctx, scope, bookingId);

            return error is not null
                ? Result<PartyRequestView?>.Fail(error)
                : Result<PartyRequestView?>.Ok(request is null ? null : new PartyRequestView(request.Text!, request.ReadUtc));
        }
        catch (Exception ex)
        {
            return Result<PartyRequestView?>.Fail($"Failed to load the request: {ex.Message}");
        }
    }

    public async Task<Result<bool>> MarkReadAsync(LocationScope scope, Guid bookingId, string textRead, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await factory.CreateDbContextAsync();
            (PartyBookingRequest? request, string? error) = await LoadAsync(ctx, scope, bookingId);

            if (error is not null)
            {
                return Result<bool>.Fail(error);
            }

            // An import can change it while the page is open, and nobody has read the new one.
            if (request?.Text != textRead)
            {
                return Result<bool>.Fail("The request has changed since you opened this. Reload the page to read it.");
            }

            if (request.ReadUtc is null)
            {
                request.MarkRead(timeProvider.GetUtcNow().UtcDateTime, actingUserId);
                await ctx.SaveChangesAsync();
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to mark the request as read: {ex.Message}");
        }
    }

    private static async Task<(PartyBookingRequest? Request, string? Error)> LoadAsync(ApplicationDbContext ctx, LocationScope scope, Guid bookingId)
    {
        PartyBooking? booking = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Party whose typed request is being opened, to check who may see it")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == bookingId);

        if (booking is null)
        {
            return (null, "Party not found.");
        }

        if (!SchedulingAccess.CanManageLocation(scope, booking.LocationId))
        {
            return (null, NoAccess);
        }

        PartyBookingRequest? request = await ctx.PartyBookingRequests
            .TagWith("What the customer typed when they booked this party")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.PartyBookingId == bookingId && x.Text != null);

        return (request, null);
    }
}
