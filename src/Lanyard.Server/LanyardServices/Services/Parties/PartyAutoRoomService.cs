using Lanyard.Application.Services.Locations;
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
    public const string WholeVenue = "Whole venue";
    public const string NoRoom = "No room";

    // The longest a party can be.
    public const int MaxMinutes = 1440;

    private const string NoAccess = "Only an Admin can change the room rules.";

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
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            return await FindLocationAsync(ctx, scope, locationId) is null
                ? Result<AutoRooms>.Fail(NoAccess)
                : Result<AutoRooms>.Ok(await DescribeAsync(ctx, locationId));
        }
        catch (Exception ex)
        {
            return Result<AutoRooms>.Fail($"Failed to load the room rules: {ex.Message}");
        }
    }

    public async Task<Result<PartyRoomSetup?>> GetSetupAsync(int locationId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            return Result<PartyRoomSetup?>.Ok(await PartyRoomAssigner.LoadSetupAsync(ctx, locationId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't load the party room rules at location {LocationId}", locationId);

            return Result<PartyRoomSetup?>.Fail($"Failed to load the room rules: {ex.Message}");
        }
    }

    public async Task<Result<AutoRoomsPreview>> PreviewAsync(LocationScope scope, int locationId, AutoRoomsInput input)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            if (await FindLocationAsync(ctx, scope, locationId) is not Location location)
            {
                return Result<AutoRoomsPreview>.Fail(NoAccess);
            }

            List<PartyRoom> rooms = [.. (await LoadRoomsAsync(ctx, locationId)).Where(x => x.IsActive)];

            if (Problem(input, rooms) is string problem)
            {
                return Result<AutoRoomsPreview>.Fail(problem);
            }

            List<PartyBooking> bookings = await ComingAsync(ctx, locationId, Now);
            PartyRoomSetup setup = PartyRoomRules.Setup(
                new PartyLocationSettings { LocationId = locationId, AutoRoomClearMinutes = input.ClearMinutes },
                input.Rules.Select((rule, i) => Onto(new PartyRoomRule { CompanyId = location.CompanyId, LocationId = locationId }, rule, i, rooms)), rooms);
            (Dictionary<Guid, PartyPlace> plan, List<AutoRoomChange> places) = Places(setup, bookings, Now);
            List<string> names = [.. rooms.Select(x => x.Name)];
            names.AddRange(places.SelectMany(x => new[] { x.From, x.To }).OfType<string>()
                .Where(x => x != WholeVenue && !names.Any(name => PartyRooms.Matches(name, x)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase));

            AutoRoomCount Count(string name, Func<string?, bool> isIt) => new(name, places.Count(x => isIt(x.From)), places.Count(x => isIt(x.To)));

            return Result<AutoRoomsPreview>.Ok(new AutoRoomsPreview(
                [
                    .. names.Select(name => Count(name, x => x is not null && PartyRooms.Matches(name, x))),
                    Count(WholeVenue, x => x == WholeVenue),
                    Count(NoRoom, x => x is null)
                ],
                [.. places.Where(x => !IsSame(x.From, x.To) || (x.To is null && plan.ContainsKey(x.Id)))]));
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
            return await PartySaves.RetryAsync(async () =>
            {
                await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

                if (await FindLocationAsync(ctx, scope, locationId) is not Location location)
                {
                    return Result<AutoRooms>.Fail(NoAccess);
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

                settings.AutoRoomEnabled = input.IsOn;
                (settings.UpdateDate, settings.UpdatedByUserId) = (Now, actingUserId);

                if (!input.IsOn)
                {
                    await ctx.SaveChangesAsync();
                }
                else
                {
                    List<PartyRoom> rooms = [.. (await LoadRoomsAsync(ctx, locationId)).Where(x => x.IsActive)];

                    if (Problem(input, rooms) is string problem)
                    {
                        return Result<AutoRooms>.Fail(problem);
                    }

                    settings.AutoRoomClearMinutes = input.ClearMinutes;
                    settings.AutoRoomSinceUtc = input.IncludeBooked ? null : Now;
                    await SaveRulesAsync(ctx, location, input.Rules, rooms, actingUserId);

                    if (input.IncludeBooked)
                    {
                        await _roomAssigner.SaveAndPlaceAllAsync(ctx, locationId);
                    }
                    else
                    {
                        await ForgetUnplacedAsync(ctx, locationId);
                        await ctx.SaveChangesAsync();
                    }

                    _partySchedule?.Invalidate(locationId);
                }

                _logger.LogInformation("User {UserId} set automatic party rooms to {IsOn} at location {LocationId} with {Count} rule(s) (parties already booked: {IncludeBooked})",
                    actingUserId, input.IsOn, locationId, input.Rules.Count, input.IncludeBooked);

                return Result<AutoRooms>.Ok(await DescribeAsync(ctx, locationId));
            });
        }
        catch (Exception ex)
        {
            return Result<AutoRooms>.Fail($"Failed to save the room rules: {ex.Message}");
        }
    }

    private async Task SaveRulesAsync(ApplicationDbContext ctx, Location location, List<AutoRoomRule> rules, List<PartyRoom> rooms, string actingUserId)
    {
        Dictionary<Guid, PartyRoomRule> saved = await ctx.PartyRoomRules
            .TagWith("A location's party room rules, tracked to change them")
            .TagWithCallSite()
            .Where(x => x.LocationId == location.Id && x.IsActive)
            .ToDictionaryAsync(x => x.Id);

        for (int i = 0; i < rules.Count; i++)
        {
            if (!saved.Remove(rules[i].Id, out PartyRoomRule? row))
            {
                row = new PartyRoomRule { Id = Guid.NewGuid(), CompanyId = location.CompanyId, LocationId = location.Id };
                ctx.PartyRoomRules.Add(row);
            }

            Onto(row, rules[i], i, rooms);
            (row.UpdateDate, row.UpdatedByUserId) = (Now, actingUserId);
        }

        foreach (PartyRoomRule removed in saved.Values)
        {
            (removed.IsActive, removed.UpdateDate, removed.UpdatedByUserId) = (false, Now, actingUserId);
        }
    }

    private static PartyRoomRule Onto(PartyRoomRule row, AutoRoomRule rule, int order, List<PartyRoom> rooms)
    {
        row.SortOrder = order;
        row.AllOthers = rule.AllOthers;
        row.Words = rule.AllOthers || PartyRoomRules.ParseWords(rule.Words) is not { Count: > 0 } words ? null : string.Join(", ", words);
        row.AnyPrivateHire = !rule.AllOthers && rule.AnyPrivateHire;
        row.WholeVenue = rule.WholeVenue;
        row.RoomIds = rule.WholeVenue ? [] : [.. rule.RoomIds.Distinct().Where(id => rooms.Any(x => x.Id == id))];
        (row.FromMinutes, row.ForMinutes) = rule.WholeVenue ? (0, null) : (rule.FromMinutes, rule.ForMinutes);

        return row;
    }

    // A party the rules left without a room before would otherwise still be waiting for one, and get it
    // although only new bookings were asked for.
    private async Task ForgetUnplacedAsync(ApplicationDbContext ctx, int locationId)
    {
        List<PartyBooking> unplaced = await ctx.PartyBookings
            .TagWith("Coming parties automatic rooms left without a room, tracked to leave them alone now")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.EndUtc > Now && x.Room == null && x.RoomSource == PartyRoomSource.Automatic)
            .ToListAsync();

        foreach (PartyBooking party in unplaced)
        {
            party.RoomSource = PartyRoomSource.NotChosen;
        }
    }

    // Says which rule, counting from 1 as the page does.
    private static string? Problem(AutoRoomsInput input, List<PartyRoom> rooms)
    {
        if (input.ClearMinutes is < 0 or > MaxMinutes)
        {
            return $"The time to clear a room must be between 0 and {MaxMinutes} minutes.";
        }

        if (input.Rules.Count(x => x.AllOthers) != 1 || !input.Rules[^1].AllOthers)
        {
            return "The last rule must be the one for all other parties, and there can only be one.";
        }

        for (int i = 0; i < input.Rules.Count; i++)
        {
            if (Problem(input.Rules[i], rooms.Select(x => x.Id)) is string problem)
            {
                return $"Rule {i + 1}: {problem}";
            }
        }

        return null;
    }

    /// <summary>What's wrong with one rule, or null. Rooms are the ones that haven't been removed.</summary>
    public static string? Problem(AutoRoomRule rule, IEnumerable<Guid> rooms)
    {
        IReadOnlyList<string> words = PartyRoomRules.ParseWords(rule.Words);

        return !rule.AllOthers && words.Count == 0 && !rule.AnyPrivateHire ? "Enter at least one word, or choose any private hire."
            : string.Join(", ", words).Length > PartyRoomRule.WordsMaxLength ? $"Keep the words under {PartyRoomRule.WordsMaxLength} characters."
            : rule.WholeVenue ? null
            : !rooms.Any(rule.RoomIds.Contains) ? "Choose at least one room."
            : rule.FromMinutes is < 0 or > MaxMinutes ? $"The minutes after arrival must be between 0 and {MaxMinutes}."
            : rule.ForMinutes is < 1 or > MaxMinutes ? $"The length must be between 1 and {MaxMinutes} minutes."
            : null;
    }

    private async Task<AutoRooms> DescribeAsync(ApplicationDbContext ctx, int locationId)
    {
        PartyLocationSettings settings = await ctx.PartyLocationSettings
            .AsNoTracking()
            .TagWith("Whether a location's party rooms are set automatically")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.LocationId == locationId) ?? new PartyLocationSettings { LocationId = locationId };

        List<PartyRoomRule> rows = await ctx.PartyRoomRules
            .AsNoTracking()
            .TagWith("A location's party room rules in order, for the Booking import page")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.IsActive)
            .OrderBy(x => x.AllOthers)
            .ThenBy(x => x.SortOrder)
            .ToListAsync();

        List<PartyRoom> rooms = await LoadRoomsAsync(ctx, locationId);
        List<AutoRoomRule> rules = [.. rows.Select(x => new AutoRoomRule(x.Id, x.Words, x.AnyPrivateHire, x.AllOthers, x.WholeVenue, x.RoomIds, x.FromMinutes, x.ForMinutes))];

        // There is always one for everyone else, so the page has something to start from.
        if (rules.LastOrDefault()?.AllOthers != true)
        {
            rules.Add(new AutoRoomRule(Guid.Empty, null, false, AllOthers: true, false, [.. rooms.Where(x => x.IsActive).Select(x => x.Id)]));
        }

        PartyRoomSetup setup = PartyRoomRules.Setup(settings, rows, [.. rooms.Where(x => x.IsActive)]);
        List<PartyBooking> coming = [.. (await ComingAsync(ctx, locationId, Now)).Where(x => x.StartUtc > Now)];

        return new AutoRooms(
            settings.AutoRoomEnabled,
            settings.AutoRoomClearMinutes,
            rules,
            settings.AutoRoomSinceUtc is null,
            rows.Count == 0 ? null : rows.Max(x => x.UpdateDate),
            [.. rooms.Where(x => x.IsActive || rules.Any(rule => rule.RoomIds.Contains(x.Id))).Select(x => new AutoRoomOption(x.Id, x.Name, !x.IsActive, x.MaxChildren))],
            [.. coming
                .Where(x => x.HireKind != PrivateHireKind.LaserTagAndPlay)
                .GroupBy(x => (Type: x.PartyType.Trim(), x.HireKind))
                .Select(x => new UpcomingPartyType(x.Key.Type, x.Key.HireKind, x.Count()))
                .OrderByDescending(x => x.Parties)
                .ThenBy(x => x.PartyType)],
            !settings.AutoRoomEnabled ? [] :
            [
                .. coming
                    .Where(x => PartyRooms.Normalise(x.Room) is null && !x.TakesWholeVenue && x.RoomSource != PartyRoomSource.Person)
                    .Select(x => new PartyNeedingRoom(x.Id, Name(x), x.StartUtc, x.ExpectedChildren, PartyRoomRules.TooBigFor(x, setup), PartyRoomRules.NoRoomIsBigEnough(x, setup), x.IsPrivateHire))
            ]);
    }

    // The scope check, and the company the rules belong to. An Admin's own company only.
    private static async Task<Location?> FindLocationAsync(ApplicationDbContext ctx, LocationScope scope, int locationId) =>
        !scope.IsAdmin ? null : await ctx.Locations
            .AsNoTracking()
            .TagWith("The location whose party room rules are being opened or changed")
            .TagWithCallSite()
            .FirstOrDefaultAsync(x => x.Id == locationId && x.CompanyId == scope.CompanyId && x.IsActive);

    private static Task<List<PartyRoom>> LoadRoomsAsync(ApplicationDbContext ctx, int locationId) => ctx.PartyRooms
        .AsNoTracking()
        .TagWith("A location's party rooms in the diary's order, with removed ones, for its room rules")
        .TagWithCallSite()
        .Where(x => x.LocationId == locationId)
        .OrderBy(x => x.SortOrder)
        .ThenBy(x => x.Name)
        .ToListAsync();

    // From yesterday, for a party that runs past midnight.
    private static Task<List<PartyBooking>> ComingAsync(ApplicationDbContext ctx, int locationId, DateTime nowUtc)
    {
        DateTime fromUtc = RotaTime.StartOfDayUtc(RotaTime.Today(nowUtc).AddDays(-1));

        return ctx.PartyBookings
            .AsNoTracking()
            .TagWith("Coming parties at a location, to say which rooms its rules would give them")
            .TagWithCallSite()
            .Where(x => x.LocationId == locationId && x.Status == PartyBookingStatus.Booked && x.StartUtc >= fromUtc)
            .OrderBy(x => x.StartUtc)
            .ToListAsync();
    }

    // Where each coming party is, and where this setup would put it.
    private static (Dictionary<Guid, PartyPlace> Plan, List<AutoRoomChange> Places) Places(PartyRoomSetup setup, List<PartyBooking> bookings, DateTime nowUtc)
    {
        HashSet<DateOnly> days = [.. bookings.Select(x => RotaTime.LocalDate(x.StartUtc)).Where(x => x >= RotaTime.Today(nowUtc))];
        Dictionary<Guid, PartyPlace> plan = PartyRoomRules.Plan(setup, bookings, days, new HashSet<Guid>(), new HashSet<Guid>(), nowUtc);

        return (plan, [.. bookings
            .Where(x => x.StartUtc > nowUtc)
            .Select(x => new AutoRoomChange(x.Id, Name(x), x.StartUtc, Place(x),
                plan.TryGetValue(x.Id, out PartyPlace? place) ? place.WholeVenue ? WholeVenue : place.Room : Place(x), x.ExpectedChildren, x.IsPrivateHire))]);
    }

    /// <summary>The coming parties that this setup would put somewhere else.</summary>
    internal static async Task<List<AutoRoomChange>> MovesAsync(ApplicationDbContext ctx, int locationId, PartyRoomSetup setup, DateTime nowUtc) =>
        [.. Places(setup, await ComingAsync(ctx, locationId, nowUtc), nowUtc).Places.Where(x => !IsSame(x.From, x.To))];

    private static string? Place(PartyBooking party) => PartyRooms.Normalise(party.Room) ?? (party.TakesWholeVenue ? WholeVenue : null);

    private static bool IsSame(string? from, string? to) => from is null || to is null ? from == to : PartyRooms.Matches(from, to);

    private static string Name(PartyBooking party) =>
        party.IsPrivateHire ? string.IsNullOrWhiteSpace(party.ContactName) ? "Private hire" : party.ContactName
        : string.IsNullOrWhiteSpace(party.ChildName) ? "Party"
        : party.ChildAgeTurning is int age ? $"{party.ChildName}, turning {age}" : party.ChildName;
}
