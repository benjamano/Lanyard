using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Parties;

public class PartyAutoRoomService(
    IDbContextFactory<ApplicationDbContext> factory,
    IPartyRoomAssigner roomAssigner,
    TimeProvider timeProvider,
    ILogger<PartyAutoRoomService> logger,
    IPartyScheduleProvider? partySchedule = null) : IPartyAutoRoomService
{
    private const string NoAccess = "You can only change party settings for your own location.";
    private const int MaxWordsLength = 200;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly IPartyRoomAssigner _roomAssigner = roomAssigner;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<PartyAutoRoomService> _logger = logger;
    private readonly IPartyScheduleProvider? _partySchedule = partySchedule;

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<AutoRooms>> GetAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<AutoRooms>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            return Result<AutoRooms>.Ok(await DescribeAsync(ctx, locationId));
        }
        catch (Exception ex)
        {
            return Result<AutoRooms>.Fail($"Failed to load automatic rooms: {ex.Message}");
        }
    }

    public async Task<Result<AutoRoomsPreview>> PreviewAsync(LocationScope scope, int locationId, string? laserWords, Guid? laserRoomId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<AutoRoomsPreview>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();
            List<PartyRoom> rooms = await LoadRoomsAsync(ctx, locationId);

            if (Problem(laserWords, laserRoomId, rooms) is string problem)
            {
                return Result<AutoRoomsPreview>.Fail(problem);
            }

            List<PartyBooking> bookings = await ComingAsync(ctx, locationId);
            PartyRoomRule rule = new(PartyRoomRules.ParseWords(laserWords), rooms.First(x => x.Id == laserRoomId).Name, [.. rooms.Select(x => x.Name)], null);
            Dictionary<Guid, string?> plan = PartyRoomRules.Plan(rule, bookings, Days(bookings), new HashSet<Guid>(), Now, startAgain: true);

            return Result<AutoRoomsPreview>.Ok(new AutoRoomsPreview(
                [.. rooms.Select(room => new AutoRoomCount(room.Name, plan.Values.Count(x => x is not null && PartyRooms.Matches(x, room.Name))))],
                [.. bookings.Where(x => plan.TryGetValue(x.Id, out string? room) && room is null && !PartyRoomRules.TakesEveryRoom(x)).Select(Describe)]));
        }
        catch (Exception ex)
        {
            return Result<AutoRoomsPreview>.Fail($"Failed to work out the rooms: {ex.Message}");
        }
    }

    public async Task<Result<AutoRooms>> SaveAsync(LocationScope scope, int locationId, AutoRoomsInput input, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<AutoRooms>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (input.IsOn && Problem(input.LaserWords, input.LaserRoomId, await LoadRoomsAsync(ctx, locationId)) is string problem)
            {
                return Result<AutoRooms>.Fail(problem);
            }

            PartyLocationSettings? settings = await ctx.PartyLocationSettings
                .TagWith("A location's party settings, tracked to change its automatic rooms")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            if (settings is null)
            {
                settings = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = locationId };
                ctx.PartyLocationSettings.Add(settings);
            }

            bool switchedOn = input.IsOn && !settings.AutoRoomEnabled;
            settings.AutoRoomEnabled = input.IsOn;
            settings.UpdateDate = Now;
            settings.UpdatedByUserId = actingUserId;

            if (!input.IsOn)
            {
                await ctx.SaveChangesAsync();
            }
            else
            {
                settings.AutoRoomWords = string.Join(", ", PartyRoomRules.ParseWords(input.LaserWords));
                settings.AutoRoomId = input.LaserRoomId;

                if (switchedOn)
                {
                    settings.AutoRoomSinceUtc = input.IncludeBooked ? null : Now;
                }

                if (switchedOn && !input.IncludeBooked)
                {
                    await ForgetUnplacedAsync(ctx, locationId);
                    await ctx.SaveChangesAsync();
                }
                else
                {
                    await _roomAssigner.SaveAndPlaceAllAsync(ctx, locationId, startAgain: true);
                }

                _partySchedule?.Invalidate(locationId);
            }

            _logger.LogInformation("User {UserId} set automatic party rooms to {IsOn} at location {LocationId} (parties already booked: {IncludeBooked})",
                actingUserId, input.IsOn, locationId, settings.AutoRoomSinceUtc is null);

            return Result<AutoRooms>.Ok(await DescribeAsync(ctx, locationId));
        }
        catch (Exception ex)
        {
            return Result<AutoRooms>.Fail($"Failed to save automatic rooms: {ex.Message}");
        }
    }

    // A party left without a room the last time this was on would otherwise still be waiting for one,
    // and get it although only new bookings were asked for.
    private async Task ForgetUnplacedAsync(ApplicationDbContext ctx, int locationId)
    {
        List<PartyBooking> unplaced = await ctx.PartyBookings
            .TagWith("Coming parties automatic rooms once left without a room, tracked to leave them alone now")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.EndUtc > Now && x.Room == null && x.RoomSource == PartyRoomSource.Automatic)
            .ToListAsync();

        foreach (PartyBooking party in unplaced)
        {
            party.RoomSource = PartyRoomSource.NotChosen;
        }
    }

    private static string? Problem(string? laserWords, Guid? laserRoomId, List<PartyRoom> rooms)
    {
        IReadOnlyList<string> words = PartyRoomRules.ParseWords(laserWords);

        return words.Count == 0 ? "Enter at least one word that laser party types contain."
            : string.Join(", ", words).Length > MaxWordsLength ? $"Keep the words under {MaxWordsLength} characters."
            : !rooms.Any(x => x.Id == laserRoomId) ? "Choose the laser room."
            : null;
    }

    private async Task<AutoRooms> DescribeAsync(ApplicationDbContext ctx, int locationId)
    {
        PartyLocationSettings? settings = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("A location's automatic party rooms setting and its laser room")
            .TagWithCallSite()
            .Include(x => x.AutoRoom)
            .FirstOrDefaultAsync(x => x.LocationId == locationId);

        PartyRoom? room = settings?.AutoRoom;
        bool isOn = settings?.AutoRoomEnabled == true;
        DateTime? sinceUtc = settings?.AutoRoomSinceUtc;

        List<PartyNeedingRoom> needRoom = !isOn || room?.IsActive != true ? [] :
            [.. (await ComingAsync(ctx, locationId)).Where(x => x.EndUtc > Now && PartyRoomRules.NeedsRoom(x, sinceUtc)).Select(Describe)];

        return new AutoRooms(isOn, settings?.AutoRoomWords ?? PartyRoomRules.DefaultWords, room?.IsActive == true ? room.Id : null, room?.Name,
            LaserRoomRemoved: isOn && room?.IsActive != true, CoversBooked: isOn && sinceUtc is null, needRoom);
    }

    private static Task<List<PartyRoom>> LoadRoomsAsync(ApplicationDbContext ctx, int locationId) => ctx.PartyRooms
        .AsNoTracking()
        .TagWith("Active party rooms at a location in the diary's order, for the automatic rooms setting")
        .TagWithCallSite()
        .Where(x => x.LocationId == locationId && x.IsActive)
        .OrderBy(x => x.SortOrder)
        .ThenBy(x => x.Name)
        .ToListAsync();

    // From yesterday, for a party that runs past midnight.
    private Task<List<PartyBooking>> ComingAsync(ApplicationDbContext ctx, int locationId)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(RotaTime.Today(Now).AddDays(-1));

        return ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Coming parties at a location, to say which rooms they would get or still need")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= fromUtc)
            .OrderBy(x => x.StartUtc)
            .ToListAsync();
    }

    private HashSet<DateOnly> Days(List<PartyBooking> bookings) =>
        [.. bookings.Select(x => RotaTime.LocalDate(x.StartUtc)).Where(x => x >= RotaTime.Today(Now))];

    private static PartyNeedingRoom Describe(PartyBooking party) => new(
        party.Id,
        party.IsPrivateHire ? string.IsNullOrWhiteSpace(party.ContactName) ? "Private hire" : party.ContactName
            : string.IsNullOrWhiteSpace(party.ChildName) ? "Party"
            : party.ChildAgeTurning is int age ? $"{party.ChildName}, turning {age}" : party.ChildName,
        party.StartUtc);
}
