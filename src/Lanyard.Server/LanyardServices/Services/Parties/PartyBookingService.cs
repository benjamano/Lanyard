using System.Net.Mail;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Parties;

// partySchedule, staffingWatch and roomAssigner are optional only so tests that don't care about them
// can leave them out; the app always registers them. Every booking write clears the schedule cache so
// party-time automation and venue screens see the change within a tick, and asks the staffing watch
// whether the party's day (and the day it moved from) still has the right party staff on the rota.
public class PartyBookingService(
    IDbContextFactory<ApplicationDbContext> factory,
    IPartyScheduleProvider? partySchedule = null,
    IPartyStaffingWatch? staffingWatch = null,
    IPartyRoomAssigner? roomAssigner = null) : IPartyBookingService
{
    private const string NoAccess = "You can only manage parties at your own location.";
    private const string HasWholeVenue = "This party has the whole venue, so it can't be given a room.";

    /// <summary>The forms check before they save, so they only get this when it happens in the same moment.
    /// An agent is told it too, so it must never say what the change was.</summary>
    public const string ChangedMeanwhile = "Someone else changed the same part of this booking while it was being saved. Nothing was saved.";

    private const string ParentHasConfirmed = "The parent has confirmed numbers or allergies since you opened this. Reload the page, then make your change.";

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly IPartyScheduleProvider? _partySchedule = partySchedule;
    private readonly IPartyStaffingWatch? _staffingWatch = staffingWatch;
    private readonly IPartyRoomAssigner? _roomAssigner = roomAssigner;

    public async Task<Result<List<PartyBooking>>> GetBookingsAsync(LocationScope scope, int locationId, DateOnly from, DateOnly to, bool includeCancelled = false)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<PartyBooking>>.Fail(NoAccess);
            }

            DateTime fromUtc = RotaTime.StartOfDayUtc(from);
            DateTime toUtc = RotaTime.StartOfDayUtc(to.AddDays(1));

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<PartyBooking> bookings = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Party bookings at a location in a date range with their hosts, for the party calendar")
                .TagWithCallSite()
                .Include(x => x.PartyHost)
                .Where(x => x.LocationId == locationId && x.StartUtc >= fromUtc && x.StartUtc < toUtc)
                .Where(x => includeCancelled || x.Status == PartyBookingStatus.Booked)
                .OrderBy(x => x.StartUtc)
                .ThenBy(x => x.ChildName)
                .ToListAsync();

            return Result<List<PartyBooking>>.Ok(bookings);
        }
        catch (Exception ex)
        {
            return Result<List<PartyBooking>>.Fail($"Failed to load parties: {ex.Message}");
        }
    }

    public async Task<Result<PartyBooking>> GetBookingAsync(LocationScope scope, Guid bookingId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyBooking? booking = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("One party booking with its host and location, by id")
                .TagWithCallSite()
                .Include(x => x.PartyHost)
                .Include(x => x.Location)
                .FirstOrDefaultAsync(x => x.Id == bookingId);

            if (booking is null)
            {
                return Result<PartyBooking>.Fail("Party not found.");
            }

            if (!SchedulingAccess.CanManageLocation(scope, booking.LocationId))
            {
                return Result<PartyBooking>.Fail(NoAccess);
            }

            return Result<PartyBooking>.Ok(booking);
        }
        catch (Exception ex)
        {
            return Result<PartyBooking>.Fail($"Failed to load the party: {ex.Message}");
        }
    }

    public async Task<Result<PartyBooking>> SaveBookingAsync(LocationScope scope, PartyBooking booking, string actingUserId, PartyBooking? opened = null)
    {
        try
        {
            (Result<PartyBooking> result, PartyBooking? before, bool staffingChanged) =
                await PartySaves.RetryAsync(() => LoadAndSaveAsync(scope, booking, actingUserId, opened));

            if (result.Data is not PartyBooking saved)
            {
                return result;
            }

            _partySchedule?.Invalidate(saved.LocationId);

            if (before is not null && before.LocationId != saved.LocationId)
            {
                _partySchedule?.Invalidate(before.LocationId);
            }

            if (staffingChanged)
            {
                await CheckStaffingAsync(saved.LocationId, saved.StartUtc, before?.LocationId, before?.StartUtc, actingUserId);
            }

            return result;
        }
        catch (Exception ex)
        {
            return Result<PartyBooking>.Fail($"Failed to save the party: {ex.Message}");
        }
    }

    // Before is the booking as it was, or null for a new one.
    private async Task<(Result<PartyBooking> Result, PartyBooking? Before, bool StaffingChanged)> LoadAndSaveAsync(
        LocationScope scope, PartyBooking booking, string actingUserId, PartyBooking? opened)
    {
        if (!SchedulingAccess.CanManageLocation(scope, booking.LocationId))
        {
            return Refuse(NoAccess);
        }

        Normalise(booking);

        string? validationError = Validate(booking);

        if (validationError is not null)
        {
            return Refuse(validationError);
        }

        await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
        PartyBooking? existing = null;

        if (booking.Id != Guid.Empty)
        {
            existing = await ctx.PartyBookings.TagWith("Existing party booking being edited, by id").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == booking.Id);

            if (existing is null)
            {
                return Refuse("Party not found.");
            }

            // Moving a party to another location needs access to both ends.
            if (!SchedulingAccess.CanManageLocation(scope, existing.LocationId))
            {
                return Refuse(NoAccess);
            }

            if (opened is not null)
            {
                (booking, PartyDetails both) = PartyBookingMerge.Merge(booking, opened, existing);

                if (both != PartyDetails.None)
                {
                    return Refuse(ChangedMeanwhile);
                }

                // Two changes that are each fine can still be wrong together.
                Normalise(booking);

                if (Validate(booking) is string mergedError)
                {
                    return Refuse(mergedError);
                }
            }
        }

        Location? location = await ctx.Locations
            .AsNoTracking()
            .TagWith("Active location a party is being booked at")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == booking.LocationId && x.IsActive);

        if (location is null)
        {
            return Refuse("That location doesn't exist or has been closed.");
        }

        if (booking.PartyHostUserId is string hostId)
        {
            bool hostWorksHere = await ctx.UserLocationMemberships
                .AsNoTracking()
                .TagWith("Whether the chosen party host works at this location")
                .TagWithCallSite()
                .AnyAsync(x => x.UserId == hostId && x.LocationId == booking.LocationId);

            // Someone who has left since can stay on a party they were already down for, or nothing
            // else about it could be changed.
            bool alreadyHost = !hostWorksHere && booking.Id != Guid.Empty && await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Whether the party already has this host at this location")
                .TagWithCallSite()
                .AnyAsync(x => x.Id == booking.Id && x.PartyHostUserId == hostId && x.LocationId == booking.LocationId);

            if (!hostWorksHere && !alreadyHost)
            {
                return Refuse("The party host must be a member of staff at this location.");
            }
        }

        DateTime now = DateTime.UtcNow;
        PartyBooking saved;
        PartyBooking? before = existing?.Copy();

        // Only a change party staffing depends on is worth a check: a check after (say) a notes
        // edit would bring back an alert a manager had resolved by hand, with another push.
        bool staffingChanged = true;

        if (existing is null || before is null)
        {
            // A fresh row rather than the caller's object, so a failed save leaves their form
            // exactly as it was (no half-assigned Id that would turn the retry into an update).
            saved = new PartyBooking
            {
                Id = Guid.NewGuid(),
                CompanyId = location.CompanyId,
                LocationId = booking.LocationId,
                Status = PartyBookingStatus.Booked,
                CreateDate = now,
                CreateByUserId = actingUserId
            };

            CopyEditableFields(booking, saved);
            (saved.Room, saved.RoomSource) = (booking.Room, booking.Room is null ? PartyRoomSource.NotChosen : PartyRoomSource.Person);
            ctx.PartyBookings.Add(saved);
        }
        else
        {
            // The form was filled in before the parent answered, so saving it would put back the
            // old numbers or lose their allergies. Unless it has theirs, when there's nothing to lose.
            bool changesAnswers = booking.ExpectedChildren != existing.ExpectedChildren || booking.ExpectedAdults != existing.ExpectedAdults
                || !PartyBooking.SameAllergies(booking.AllergyNotes, existing.AllergyNotes);

            if (changesAnswers && await ctx.PartyParentLinks
                .AsNoTracking()
                .TagWith("Whether the parent has confirmed since this booking form was opened")
                .TagWithCallSite()
                .AnyAsync(x => x.PartyBookingId == existing.Id && x.ConfirmedUtc != null && x.ConfirmedUtc > (booking.UpdateDate ?? DateTime.MinValue)))
            {
                return Refuse(ParentHasConfirmed);
            }

            existing.LocationId = booking.LocationId;
            existing.CompanyId = location.CompanyId;
            existing.UpdateDate = now;
            existing.UpdateByUserId = actingUserId;
            CopyEditableFields(booking, existing);

            // A hire's form has no party type, but room rules and the import go by the one from Just Step.
            if (existing.ExternalRef is not null && existing.IsPrivateHire)
            {
                existing.PartyType = before.PartyType ?? string.Empty;
            }

            SetRoom(booking, existing, movedLocation: existing.LocationId != before.LocationId);

            staffingChanged = existing.LocationId != before.LocationId || existing.StartUtc != before.StartUtc
                || existing.EndUtc != before.EndUtc || existing.HireKind != before.HireKind
                || !string.Equals(PartyStaffingRule.Normalise(existing.PartyType), PartyStaffingRule.Normalise(before.PartyType), StringComparison.OrdinalIgnoreCase);

            saved = existing;
        }

        await SaveWithRoomsAsync(ctx, saved.LocationId, saved.StartUtc, before?.LocationId, before?.StartUtc);

        return (Result<PartyBooking>.Ok(saved), before, staffingChanged);

        static (Result<PartyBooking>, PartyBooking?, bool) Refuse(string why) => (Result<PartyBooking>.Fail(why), null, false);
    }

    public async Task<Result<PartyStaffingAlertView?>> GetStaffingAlertAsync(LocationScope scope, Guid bookingId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyBooking? booking = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Party booking whose staffing alert is being checked, by id")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == bookingId);

            if (booking is null)
            {
                return Result<PartyStaffingAlertView?>.Fail("Party not found.");
            }

            if (!SchedulingAccess.CanManageLocation(scope, booking.LocationId))
            {
                return Result<PartyStaffingAlertView?>.Fail(NoAccess);
            }

            DateOnly day = RotaTime.LocalDate(booking.StartUtc);
            string key = PartyStaffingAlerts.DedupKey(booking.LocationId, day);

            OperationsAlert? alert = await ctx.OperationsAlerts
                .AsNoTracking()
                .TagWith("Open party staffing alert for the party's day, if there is one")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.DedupKey == key && x.Type == OperationsAlertType.PartyStaffingOutOfDate
                    && x.Status != OperationsAlertStatus.Resolved);

            return Result<PartyStaffingAlertView?>.Ok(alert is null
                ? null
                : new PartyStaffingAlertView(day, alert.Title, alert.Detail, PartyStaffingAlerts.RotaLink(booking.LocationId, day)));
        }
        catch (Exception ex)
        {
            return Result<PartyStaffingAlertView?>.Fail($"Failed to check the party's staffing: {ex.Message}");
        }
    }

    public Task<Result<PartyBooking>> SetCancelledAsync(LocationScope scope, Guid bookingId, bool cancelled, string actingUserId) =>
        UpdateAsync(scope, bookingId, actingUserId, "update the party", x => x.Status = cancelled ? PartyBookingStatus.Cancelled : PartyBookingStatus.Booked,
            affectsStaffing: true, affectsRooms: true);

    public Task<Result<PartyBooking>> SetDepositPaidAsync(LocationScope scope, Guid bookingId, bool paid, string actingUserId) =>
        UpdateAsync(scope, bookingId, actingUserId, "record the deposit", x =>
        {
            x.DepositPaidUtc = paid ? x.DepositPaidUtc ?? DateTime.UtcNow : null;

            // Undoing the deposit can't leave the party "paid in full".
            if (!paid)
            {
                x.BalancePaidUtc = null;
            }
        });

    public Task<Result<PartyBooking>> SetBalancePaidAsync(LocationScope scope, Guid bookingId, bool paid, string actingUserId) =>
        UpdateAsync(scope, bookingId, actingUserId, "record the payment", x =>
        {
            x.BalancePaidUtc = paid ? x.BalancePaidUtc ?? DateTime.UtcNow : null;

            // Paying in full covers the deposit too, so the deposit is marked paid with it.
            if (paid)
            {
                x.DepositPaidUtc ??= x.BalancePaidUtc;
            }
        });

    public async Task<Result<PartyBooking>> SetRoomAsync(LocationScope scope, Guid bookingId, string? room, string actingUserId)
    {
        if (room is not null && room.Trim().Length > PartyRooms.MaxLength)
        {
            return Result<PartyBooking>.Fail($"The room can be at most {PartyRooms.MaxLength} characters.");
        }

        return await UpdateAsync(scope, bookingId, actingUserId, "change the room",
            x => (x.Room, x.RoomSource) = (PartyRooms.Normalise(room), PartyRoomSource.Person), affectsRooms: true,
            refuse: async (ctx, x) => PartyRooms.Normalise(room) is not null && x.TakesWholeVenue && _roomAssigner is not null
                && await PartyRoomAssigner.LoadSetupAsync(ctx, x.LocationId, CancellationToken.None) is PartyRoomSetup setup
                && PartyRoomRules.GivesWholeVenue(x.PartyType, x.HireKind, setup.Rules) ? HasWholeVenue : null);
    }

    public async Task<Result<List<string>>> GetPartyTypeSuggestionsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<string>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<string> types = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Most used party types at a location, for the type suggestions")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.PartyType != string.Empty)
                .GroupBy(x => x.PartyType)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => g.Key)
                .Take(20)
                .ToListAsync();

            return Result<List<string>>.Ok(types);
        }
        catch (Exception ex)
        {
            return Result<List<string>>.Fail($"Failed to load party types: {ex.Message}");
        }
    }

    public async Task<Result<List<string>>> GetRoomSuggestionsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<string>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<string?> rooms = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Most used party rooms at a location, for the room suggestions")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.Room != null && x.Room != string.Empty)
                .GroupBy(x => x.Room)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => g.Key)
                .Take(40)
                .ToListAsync();

            // Free text, so "Room 2" and "room 2 " are the same room: keep the most used spelling.
            List<string> tidy = [.. rooms
                .Select(PartyRooms.Normalise)
                .OfType<string>()
                .DistinctBy(r => r, StringComparer.OrdinalIgnoreCase)
                .Take(12)];

            return Result<List<string>>.Ok(tidy);
        }
        catch (Exception ex)
        {
            return Result<List<string>>.Fail($"Failed to load rooms: {ex.Message}");
        }
    }

    // affectsStaffing: cancelling and reinstating change the party staffing a day needs; payments don't.
    private async Task<Result<PartyBooking>> UpdateAsync(LocationScope scope, Guid bookingId, string actingUserId, string action, Action<PartyBooking> change,
        bool affectsStaffing = false, bool affectsRooms = false, Func<ApplicationDbContext, PartyBooking, Task<string?>>? refuse = null)
    {
        try
        {
            Result<PartyBooking> result = await PartySaves.RetryAsync(async () =>
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                PartyBooking? booking = await ctx.PartyBookings.TagWith("Party booking being changed, by id").TagWithCallSite().FirstOrDefaultAsync(x => x.Id == bookingId);

                if (booking is null)
                {
                    return Result<PartyBooking>.Fail("Party not found.");
                }

                if (!SchedulingAccess.CanManageLocation(scope, booking.LocationId))
                {
                    return Result<PartyBooking>.Fail(NoAccess);
                }

                if (refuse is not null && await refuse(ctx, booking) is string refusal)
                {
                    return Result<PartyBooking>.Fail(refusal);
                }

                change(booking);

                if (booking.Status == PartyBookingStatus.Cancelled)
                {
                    PartyBookingRequest? request = await ctx.PartyBookingRequests
                        .TagWith("Typed request of a party that is being cancelled, to delete it")
                        .TagWithCallSite()
                        .FirstOrDefaultAsync(x => x.PartyBookingId == bookingId);

                    request?.SetText(null);
                }

                booking.UpdateDate = DateTime.UtcNow;
                booking.UpdateByUserId = actingUserId;

                await (affectsRooms ? SaveWithRoomsAsync(ctx, booking.LocationId, booking.StartUtc) : ctx.SaveChangesAsync());

                return Result<PartyBooking>.Ok(booking);
            });

            if (result.Data is not PartyBooking saved)
            {
                return result;
            }

            _partySchedule?.Invalidate(saved.LocationId);

            if (affectsStaffing)
            {
                await CheckStaffingAsync(saved.LocationId, saved.StartUtc, null, null, actingUserId);
            }

            return result;
        }
        catch (Exception ex)
        {
            return Result<PartyBooking>.Fail($"Failed to {action}: {ex.Message}");
        }
    }

    // The party's day, and the day and location it was moved from. Never fails the save.
    private async Task CheckStaffingAsync(int locationId, DateTime startUtc, int? previousLocationId, DateTime? previousStartUtc, string actingUserId)
    {
        if (_staffingWatch is null)
        {
            return;
        }

        DateOnly day = RotaTime.LocalDate(startUtc);
        int oldLocation = previousLocationId ?? locationId;
        DateOnly oldDay = previousStartUtc is DateTime before ? RotaTime.LocalDate(before) : day;

        if (oldLocation == locationId)
        {
            await _staffingWatch.CheckDaysAsync(locationId, oldDay == day ? [day] : [oldDay, day], actingUserId);
            return;
        }

        await _staffingWatch.CheckDaysAsync(oldLocation, [oldDay], actingUserId);
        await _staffingWatch.CheckDaysAsync(locationId, [day], actingUserId);
    }

    // Sets the rooms on the party's day, and on the day and at the location it was moved from.
    private Task SaveWithRoomsAsync(ApplicationDbContext ctx, int locationId, DateTime startUtc, int? previousLocationId = null, DateTime? previousStartUtc = null)
    {
        HashSet<(int LocationId, DateOnly Day)> changed =
        [
            (previousLocationId ?? locationId, RotaTime.LocalDate(previousStartUtc ?? startUtc)),
            (locationId, RotaTime.LocalDate(startUtc))
        ];

        return _roomAssigner?.SaveAsync(ctx, [.. changed.Select(x => new PartyRoomDays(x.LocationId, [x.Day]))]) ?? ctx.SaveChangesAsync();
    }

    // A form that's been open a while shows the room the party had then. Its room only counts if someone
    // chose it there, or a room set automatically since would be lost.
    private static void SetRoom(PartyBooking from, PartyBooking to, bool movedLocation)
    {
        PartyRoomSource source = to.RoomSource is PartyRoomSource.Automatic or PartyRoomSource.WholeVenue ? PartyRoomSource.Automatic : PartyRoomSource.NotChosen;

        if (from.RoomSource == PartyRoomSource.Person || (from.RoomSource == PartyRoomSource.NotChosen && from.Room is not null))
        {
            (to.Room, to.RoomSource) = (from.Room, PartyRoomSource.Person);
        }

        // The other location's rooms are different rooms, so an automatic one doesn't go with it. Nor does
        // the blank that moving it leaves count as choosing no room.
        if (movedLocation && (to.RoomSource == PartyRoomSource.Automatic || to.Room is null))
        {
            (to.Room, to.RoomSource) = (null, source);
        }
    }

    // Everything the booking form edits. Status, payment dates and audit fields are deliberately
    // not here: they only change through their own methods. Nor is the room: see SetRoom.
    private static void CopyEditableFields(PartyBooking from, PartyBooking to)
    {
        to.StartUtc = from.StartUtc;
        to.EndUtc = from.EndUtc;
        to.EatTimeUtc = from.EatTimeUtc;
        to.LaserTagTimeUtc = from.LaserTagTimeUtc;
        to.PartyType = from.PartyType;
        to.HireKind = from.HireKind;
        to.ChildName = from.ChildName;
        to.ChildAgeTurning = from.ChildAgeTurning;
        to.ContactName = from.ContactName;
        to.ContactPhone = from.ContactPhone;
        to.ContactEmail = from.ContactEmail;
        to.ExpectedChildren = from.ExpectedChildren;
        to.ExpectedAdults = from.ExpectedAdults;
        to.MenuType = from.MenuType;
        to.PartyHostUserId = from.PartyHostUserId;
        to.AllergyNotes = from.AllergyNotes;
        to.Notes = from.Notes;
        to.TotalPrice = from.TotalPrice;
        to.DepositAmount = from.DepositAmount;
        to.PaymentNotes = from.PaymentNotes;
    }

    internal static void Normalise(PartyBooking booking)
    {
        booking.PartyType = booking.PartyType?.Trim() ?? string.Empty;
        booking.ChildName = booking.ChildName?.Trim() ?? string.Empty;
        booking.ContactName = booking.ContactName?.Trim() ?? string.Empty;
        booking.ContactPhone = booking.ContactPhone?.Trim() ?? string.Empty;
        booking.ContactEmail = NullIfBlank(booking.ContactEmail);
        booking.Room = NullIfBlank(booking.Room);
        booking.AllergyNotes = NullIfBlank(booking.AllergyNotes);
        booking.Notes = NullIfBlank(booking.Notes);
        booking.PaymentNotes = NullIfBlank(booking.PaymentNotes);
        booking.PartyHostUserId = NullIfBlank(booking.PartyHostUserId);

        // A private hire has no birthday child, food or party type; whatever the form had in those
        // boxes before it was switched to a hire isn't kept. Allergies are.
        if (booking.HireKind is not null)
        {
            booking.ChildName = string.Empty;
            booking.ChildAgeTurning = null;
            booking.PartyType = string.Empty;
            booking.EatTimeUtc = null;
            booking.LaserTagTimeUtc = null;
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Validate(PartyBooking booking)
    {
        bool hire = booking.HireKind is not null;

        if (booking.HireKind is PrivateHireKind kind && !System.Enum.IsDefined(kind))
        {
            return "Choose what the private hire is for.";
        }

        if (!hire && booking.ChildName.Length == 0)
        {
            return "Enter the birthday child's name.";
        }

        if (booking.ContactName.Length == 0)
        {
            return hire ? "Enter the name of the person who booked the hire." : "Enter the name of the parent or guardian who booked.";
        }

        if (booking.ContactPhone.Length == 0)
        {
            return "Enter a contact phone number.";
        }

        if (booking.ContactEmail is string email && !MailAddress.TryCreate(email, out _))
        {
            return "That email address doesn't look right.";
        }

        if (booking.EndUtc <= booking.StartUtc)
        {
            return hire ? "The hire must finish after it starts." : "The party must finish after it starts.";
        }

        if (booking.EatTimeUtc is DateTime eat && (eat < booking.StartUtc || eat > booking.EndUtc))
        {
            return "The eating time must be during the party.";
        }

        if (booking.LaserTagTimeUtc is DateTime laser && (laser < booking.StartUtc || laser > booking.EndUtc))
        {
            return "The laser tag time must be during the party.";
        }

        if (booking.ExpectedChildren < 1)
        {
            return hire ? "Enter how many guests are coming." : "Enter how many children are coming.";
        }

        if (booking.ExpectedAdults is < 0)
        {
            return "The number of adults can't be negative.";
        }

        if (booking.ChildAgeTurning is < 0 or > 99)
        {
            return "Enter the age the child is turning.";
        }

        if (booking.TotalPrice is < 0 || booking.DepositAmount is < 0)
        {
            return "Prices can't be negative.";
        }

        if (booking.TotalPrice is decimal total && booking.DepositAmount is decimal deposit && deposit > total)
        {
            return "The deposit can't be more than the total price.";
        }

        return null;
    }
}
