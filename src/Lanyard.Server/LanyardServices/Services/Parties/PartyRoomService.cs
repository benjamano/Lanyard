using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;

namespace Lanyard.Application.Services.Parties;

// The last four are optional only so tests that don't care about them can leave them out. partySchedule
// and automationEngine hold copies of what a rename changes.
public class PartyRoomService(
    IDbContextFactory<ApplicationDbContext> factory,
    IPartyScheduleProvider? partySchedule = null,
    IAutomationEngineService? automationEngine = null,
    IPartyRoomAssigner? roomAssigner = null,
    TimeProvider? timeProvider = null) : IPartyRoomService
{
    private const string NoAccess = "You can only change party rooms for your own location.";
    private const string NotFound = "Room not found.";

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly IPartyScheduleProvider? _partySchedule = partySchedule;
    private readonly IAutomationEngineService? _automationEngine = automationEngine;
    private readonly IPartyRoomAssigner? _roomAssigner = roomAssigner;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public async Task<Result<List<PartyRoom>>> GetRoomsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<PartyRoom>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<PartyRoom> rooms = await ctx.PartyRooms
                .AsNoTracking()
                .TagWith("Active party rooms at a location in order")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.IsActive)
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Name)
                .ToListAsync();

            return Result<List<PartyRoom>>.Ok(rooms);
        }
        catch (Exception ex)
        {
            return Result<List<PartyRoom>>.Fail($"Failed to load the party rooms: {ex.Message}");
        }
    }

    public async Task<Result<PartyRoom>> GetRoomAsync(LocationScope scope, Guid roomId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyRoom? room = await ctx.PartyRooms
                .AsNoTracking()
                .TagWith("One active party room by id")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == roomId && x.IsActive);

            return room is null ? Result<PartyRoom>.Fail(NotFound)
                : !SchedulingAccess.CanManageLocation(scope, room.LocationId) ? Result<PartyRoom>.Fail(NoAccess)
                : Result<PartyRoom>.Ok(room);
        }
        catch (Exception ex)
        {
            return Result<PartyRoom>.Fail($"Failed to load the room: {ex.Message}");
        }
    }

    public async Task<Result<List<UnlistedPartyRoom>>> GetUnlistedRoomsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<UnlistedPartyRoom>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<string> listed = await ctx.PartyRooms
                .AsNoTracking()
                .TagWith("Names of a location's party rooms, to find the rooms on bookings that aren't among them")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.IsActive)
                .Select(x => x.Name)
                .ToListAsync();

            var used = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("How many bookings at a location use each room")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.Room != null && x.Room != string.Empty)
                .GroupBy(x => x.Room!)
                .Select(g => new { Room = g.Key, Count = g.Count() })
                .ToListAsync();

            // Free text, so "Room 2" and "room 2 " are one room, under its most used spelling.
            List<UnlistedPartyRoom> unlisted = [.. used
                .Select(x => (Name: PartyRooms.Normalise(x.Room), x.Count))
                .Where(x => x.Name is not null && !listed.Any(name => PartyRooms.Matches(name, x.Name)))
                .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new UnlistedPartyRoom(g.OrderByDescending(x => x.Count).First().Name!, g.Sum(x => x.Count)))
                .OrderByDescending(x => x.Bookings)
                .ThenBy(x => x.Name)
                .Take(12)];

            return Result<List<UnlistedPartyRoom>>.Ok(unlisted);
        }
        catch (Exception ex)
        {
            return Result<List<UnlistedPartyRoom>>.Fail($"Failed to load the rooms used on bookings: {ex.Message}");
        }
    }

    public async Task<Result<PartyRoom>> AddRoomAsync(LocationScope scope, int locationId, string name, string actingUserId, int? maxChildren = null)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<PartyRoom>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<PartyRoom> rooms = await ctx.PartyRooms
                .AsNoTracking()
                .TagWith("Active party rooms at a location, to check a new one's name and put it last")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.IsActive)
                .ToListAsync();

            if ((NameError(name, rooms) ?? SizeError(maxChildren)) is string error)
            {
                return Result<PartyRoom>.Fail(error);
            }

            PartyRoom room = new()
            {
                Id = Guid.NewGuid(),
                LocationId = locationId,
                Name = PartyRooms.Normalise(name)!,
                MaxChildren = maxChildren,
                SortOrder = rooms.Count == 0 ? 0 : rooms.Max(x => x.SortOrder) + 1,
                CreateDate = DateTime.UtcNow,
                UpdateByUserId = actingUserId
            };

            ctx.PartyRooms.Add(room);
            await ctx.SaveChangesAsync();

            return Result<PartyRoom>.Ok(room);
        }
        catch (Exception ex)
        {
            return Result<PartyRoom>.Fail($"Failed to add the room: {ex.Message}");
        }
    }

    public async Task<Result<PartyRoom>> UpdateRoomAsync(LocationScope scope, Guid roomId, string name, int? maxChildren, string actingUserId)
    {
        try
        {
            return await PartySaves.RetryAsync(async () =>
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                PartyRoom? room = await FindAsync(ctx, roomId);

                if (room is null)
                {
                    return Result<PartyRoom>.Fail(NotFound);
                }

                if (!SchedulingAccess.CanManageLocation(scope, room.LocationId))
                {
                    return Result<PartyRoom>.Fail(NoAccess);
                }

                List<PartyRoom> others = await ctx.PartyRooms
                    .AsNoTracking()
                    .TagWith("The location's other party rooms, to check a new name against")
                    .TagWithCallSite()
                    .Where(x => x.LocationId == room.LocationId && x.IsActive && x.Id != roomId)
                    .ToListAsync();

                if ((NameError(name, others) ?? SizeError(maxChildren)) is string error)
                {
                    return Result<PartyRoom>.Fail(error);
                }

                string oldName = room.Name;
                string newName = PartyRooms.Normalise(name)!;

                if (oldName == newName && room.MaxChildren == maxChildren)
                {
                    return Result<PartyRoom>.Ok(room);
                }

                bool isResized = room.MaxChildren != maxChildren;
                room.Name = newName;
                room.MaxChildren = maxChildren;
                room.UpdateDate = DateTime.UtcNow;
                room.UpdateByUserId = actingUserId;

                bool rulesChanged = false;

                if (oldName != newName)
                {
                    await RenameOnBookingsAsync(ctx, room.LocationId, oldName, newName);
                    await RenameOnKiosksAsync(ctx, room.LocationId, oldName, newName);
                    await RenameInShowConditionsAsync(ctx, room.LocationId, oldName, newName);
                    rulesChanged = await RenameInAutomationsAsync(ctx, room.LocationId, oldName, newName);
                }

                await (isResized && _roomAssigner is not null ? _roomAssigner.SaveAndPlaceAllAsync(ctx, room.LocationId) : ctx.SaveChangesAsync());

                _partySchedule?.Invalidate(room.LocationId);

                if (rulesChanged)
                {
                    _automationEngine?.InvalidateRuleCache();
                }

                return Result<PartyRoom>.Ok(room);
            });
        }
        catch (Exception ex)
        {
            return Result<PartyRoom>.Fail($"Failed to save the room: {ex.Message}");
        }
    }

    public async Task<Result<List<AutoRoomChange>>> PreviewSizeAsync(LocationScope scope, Guid roomId, int? maxChildren)
    {
        try
        {
            Result<PartyRoom> found = await GetRoomAsync(scope, roomId);

            if (found.Data is not PartyRoom room || SizeError(maxChildren) is not null)
            {
                return Result<List<AutoRoomChange>>.Fail(found.Error ?? SizeError(maxChildren)!);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (room.MaxChildren == maxChildren || await PartyRoomAssigner.LoadSetupAsync(ctx, room.LocationId, CancellationToken.None) is not PartyRoomSetup setup)
            {
                return Result<List<AutoRoomChange>>.Ok([]);
            }

            Dictionary<string, int> holds = new(setup.Holds ?? new Dictionary<string, int>());
            holds.Remove(room.Name);

            if (maxChildren is int size)
            {
                holds[room.Name] = size;
            }

            return Result<List<AutoRoomChange>>.Ok(await PartyAutoRoomService.MovesAsync(ctx, room.LocationId, setup with { Holds = holds }, _timeProvider.GetUtcNow().UtcDateTime));
        }
        catch (Exception ex)
        {
            return Result<List<AutoRoomChange>>.Fail($"Failed to work out the rooms: {ex.Message}");
        }
    }

    public async Task<Result<bool>> RemoveRoomAsync(LocationScope scope, Guid roomId, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyRoom? room = await FindAsync(ctx, roomId);

            if (room is null)
            {
                return Result<bool>.Fail(NotFound);
            }

            if (!SchedulingAccess.CanManageLocation(scope, room.LocationId))
            {
                return Result<bool>.Fail(NoAccess);
            }

            room.IsActive = false;
            room.UpdateDate = DateTime.UtcNow;
            room.UpdateByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to remove the room: {ex.Message}");
        }
    }

    public async Task<Result<bool>> MoveRoomAsync(LocationScope scope, Guid roomId, int direction, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyRoom? room = await FindAsync(ctx, roomId);

            if (room is null)
            {
                return Result<bool>.Fail(NotFound);
            }

            if (!SchedulingAccess.CanManageLocation(scope, room.LocationId))
            {
                return Result<bool>.Fail(NoAccess);
            }

            List<PartyRoom> rooms = await ctx.PartyRooms
                .TagWith("Active party rooms at a location in order, to renumber after a move")
                .TagWithCallSite()
                .Where(x => x.LocationId == room.LocationId && x.IsActive)
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Name)
                .ToListAsync();

            int index = rooms.FindIndex(x => x.Id == roomId);
            int target = index + Math.Sign(direction);

            if (target < 0 || target >= rooms.Count)
            {
                return Result<bool>.Ok(false);
            }

            (rooms[index], rooms[target]) = (rooms[target], rooms[index]);

            // Renumber them all, so gaps left by removals can't make a move appear to do nothing.
            for (int i = 0; i < rooms.Count; i++)
            {
                rooms[i].SortOrder = i;
            }

            room.UpdateDate = DateTime.UtcNow;
            room.UpdateByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to move the room: {ex.Message}");
        }
    }

    private static Task<PartyRoom?> FindAsync(ApplicationDbContext ctx, Guid roomId) =>
        ctx.PartyRooms
            .TagWith("Active party room by id, tracked for a change")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == roomId && x.IsActive);

    private static string? NameError(string? name, IEnumerable<PartyRoom> others)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Enter a name for the room.";
        }

        if (name.Trim().Length > PartyRooms.MaxLength)
        {
            return $"A room's name can be at most {PartyRooms.MaxLength} characters.";
        }

        return others.Any(x => PartyRooms.Matches(name, x.Name)) ? "There's already a room with that name." : null;
    }

    private static string? SizeError(int? maxChildren) => maxChildren is < 1 or > PartyRoom.MaxChildrenLimit
        ? $"A room can hold between 1 and {PartyRoom.MaxChildrenLimit} children. Leave it blank for no limit."
        : null;

    private static async Task RenameOnBookingsAsync(ApplicationDbContext ctx, int locationId, string oldName, string newName)
    {
        List<string> spellings = await ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Every spelling of a room on a location's bookings, to rename the ones that match")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Room != null)
            .Select(x => x.Room!)
            .Distinct()
            .ToListAsync();

        List<string> matching = [.. spellings.Where(x => PartyRooms.Normalise(x) is not null && PartyRooms.Matches(oldName, x))];

        if (matching.Count == 0)
        {
            return;
        }

        List<PartyBooking> bookings = await ctx.PartyBookings
            .TagWith("A location's bookings in a room that is being renamed")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Room != null && matching.Contains(x.Room))
            .ToListAsync();

        foreach (PartyBooking booking in bookings)
        {
            booking.Room = newName;
        }
    }

    private static async Task RenameOnKiosksAsync(ApplicationDbContext ctx, int locationId, string oldName, string newName)
    {
        List<Client> kiosks = await ctx.Clients
            .TagWith("A location's kiosks that belong to a party room, for a room rename")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.PartyRoom != null)
            .ToListAsync();

        foreach (Client kiosk in kiosks.Where(x => PartyRooms.Matches(oldName, x.PartyRoom)))
        {
            kiosk.PartyRoom = newName;
        }
    }

    // The room can be on the trigger ("30 minutes before a party in Room 2") and in an "only if a
    // party is on in Room 2" condition.
    private static async Task<bool> RenameInAutomationsAsync(ApplicationDbContext ctx, int locationId, string oldName, string newName)
    {
        bool changed = false;

        List<AutomationRule> rules = await ctx.AutomationRules
            .TagWith("Automation rules for parties in a room at a location, for a room rename")
            .TagWithCallSite()
            .Where(x => x.PartyLocationId == locationId && x.PartyRoom != null)
            .ToListAsync();

        foreach (AutomationRule rule in rules.Where(x => PartyRooms.Matches(oldName, x.PartyRoom)))
        {
            rule.PartyRoom = newName;
            changed = true;
        }

        List<AutomationRuleCondition> conditions = await ctx.AutomationRuleConditions
            .TagWith("Party-in-progress automation conditions, for a room rename")
            .TagWithCallSite()
            .Where(x => x.ConditionType == AutomationConditionType.PartyInProgress)
            .ToListAsync();

        foreach (AutomationRuleCondition condition in conditions)
        {
            changed |= RenameInCondition(condition, locationId, oldName, newName);
        }

        return changed;
    }

    // Dashboard widgets and projection scenes keep the same conditions as JSON of their own.
    private static async Task RenameInShowConditionsAsync(ApplicationDbContext ctx, int locationId, string oldName, string newName)
    {
        List<DashboardWidget> widgets = await ctx.DashboardWidgets
            .TagWith("Dashboard widgets with show-only-when conditions, for a room rename")
            .TagWithCallSite()
            .Where(x => x.ShowConditionsJson != null)
            .ToListAsync();

        foreach (DashboardWidget widget in widgets)
        {
            widget.ShowConditionsJson = RenameInJson(widget.ShowConditionsJson, locationId, oldName, newName);
        }

        List<ShowScene> scenes = await ctx.ShowScenes
            .TagWith("Projection scenes with show-only-when conditions, for a room rename")
            .TagWithCallSite()
            .Where(x => x.ConditionsJson != null)
            .ToListAsync();

        foreach (ShowScene scene in scenes)
        {
            scene.ConditionsJson = RenameInJson(scene.ConditionsJson, locationId, oldName, newName);
        }
    }

    // The same text back when the room isn't in it, so nothing else about it is rewritten.
    private static string? RenameInJson(string? json, int locationId, string oldName, string newName)
    {
        List<AutomationRuleCondition> conditions = WidgetShowConditions.Parse(json);
        bool changed = false;

        foreach (AutomationRuleCondition condition in conditions)
        {
            changed |= RenameInCondition(condition, locationId, oldName, newName);
        }

        return changed ? WidgetShowConditions.Serialize(conditions) : json;
    }

    private static bool RenameInCondition(AutomationRuleCondition condition, int locationId, string oldName, string newName)
    {
        if (condition.ConditionType != AutomationConditionType.PartyInProgress
            || !AutomationConditionParameters.TryParse(condition.ParametersJson, out PartyInProgressConditionParameters? wanted)
            || wanted.LocationId != locationId
            || string.IsNullOrWhiteSpace(wanted.Room)
            || !PartyRooms.Matches(oldName, wanted.Room))
        {
            return false;
        }

        condition.ParametersJson = AutomationConditionParameters.Serialize(wanted with { Room = newName });

        return true;
    }
}
