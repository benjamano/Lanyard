using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lanyard.Application.Services.Parties;

public class PartySettingsService(IDbContextFactory<ApplicationDbContext> factory, ILogger<PartySettingsService>? logger = null) : IPartySettingsService
{
    private readonly ILogger<PartySettingsService> _logger = logger ?? NullLogger<PartySettingsService>.Instance;

    private const string NoAccess = "You can only change party settings for your own location.";

    // A day is the longest anything here could sensibly be.
    private const int MaxMinutes = 24 * 60;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;

    public async Task<Result<bool>> GetShowNamesOnScreensAsync(LocationScope scope, int companyId)
    {
        try
        {
            if (!IsInCompany(scope, companyId))
            {
                return Result<bool>.Fail("You can only see your own company's settings.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            bool? show = await ctx.Companies
                .AsNoTracking()
                .TagWith("Whether the company shows party names on kiosk screens")
                .TagWithCallSite()
                .Where(c => c.Id == companyId)
                .Select(c => (bool?)c.ShowPartyNamesOnScreens)
                .FirstOrDefaultAsync();

            return show is bool value ? Result<bool>.Ok(value) : Result<bool>.Fail("Company not found.");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to load the venue screen setting: {ex.Message}");
        }
    }

    public async Task<Result<bool>> SetShowNamesOnScreensAsync(LocationScope scope, int companyId, bool show, string actingUserId)
    {
        try
        {
            // Putting a child's name on a public screen is a company decision, so Admins only.
            if (!scope.IsAdmin || !IsInCompany(scope, companyId))
            {
                return Result<bool>.Fail("Only an Admin can change what venue screens show.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Company? company = await ctx.Companies
                .TagWith("Company by id, tracked to change its show-party-names setting")
                .TagWithCallSite()
                .FirstOrDefaultAsync(c => c.Id == companyId);

            if (company is null)
            {
                return Result<bool>.Fail("Company not found.");
            }

            company.ShowPartyNamesOnScreens = show;
            company.UpdateDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync();

            _logger.LogInformation("User {UserId} set ShowPartyNamesOnScreens to {Show} for company {CompanyId}", actingUserId, show, companyId);

            return Result<bool>.Ok(show);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to save the venue screen setting: {ex.Message}");
        }
    }

    public async Task<Result<bool>> GetSpeakNamesAloudAsync(LocationScope scope, int companyId)
    {
        try
        {
            if (!IsInCompany(scope, companyId))
            {
                return Result<bool>.Fail("You can only see your own company's settings.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            bool? speak = await ctx.Companies
                .AsNoTracking()
                .TagWith("Whether the company speaks party names aloud")
                .TagWithCallSite()
                .Where(c => c.Id == companyId)
                .Select(c => (bool?)c.SpeakPartyNamesAloud)
                .FirstOrDefaultAsync();

            return speak is bool value ? Result<bool>.Ok(value) : Result<bool>.Fail("Company not found.");
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to load the announcement setting: {ex.Message}");
        }
    }

    public async Task<Result<bool>> SetSpeakNamesAloudAsync(LocationScope scope, int companyId, bool speak, string actingUserId)
    {
        try
        {
            // Saying a child's name over every speaker in the building is a company decision.
            if (!scope.IsAdmin || !IsInCompany(scope, companyId))
            {
                return Result<bool>.Fail("Only an Admin can change what announcements say.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            Company? company = await ctx.Companies
                .TagWith("Company by id, tracked to change its speak-party-names setting")
                .TagWithCallSite()
                .FirstOrDefaultAsync(c => c.Id == companyId);

            if (company is null)
            {
                return Result<bool>.Fail("Company not found.");
            }

            company.SpeakPartyNamesAloud = speak;
            company.UpdateDate = DateTime.UtcNow;
            await ctx.SaveChangesAsync();

            _logger.LogInformation("User {UserId} set SpeakPartyNamesAloud to {Speak} for company {CompanyId}", actingUserId, speak, companyId);

            return Result<bool>.Ok(speak);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to save the announcement setting: {ex.Message}");
        }
    }

    // A platform admin has no company of their own and may manage any.
    private static bool IsInCompany(LocationScope scope, int companyId) =>
        scope.CompanyId == companyId || (scope.IsAdmin && scope.CompanyId is null);

    public async Task<Result<PartyLocationSettings>> GetSettingsAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<PartyLocationSettings>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyLocationSettings? settings = await ctx.PartyLocationSettings
                .AsNoTracking()
                .TagWith("Party settings for a location")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            return Result<PartyLocationSettings>.Ok(settings ?? new PartyLocationSettings { LocationId = locationId });
        }
        catch (Exception ex)
        {
            return Result<PartyLocationSettings>.Fail($"Failed to load party settings: {ex.Message}");
        }
    }

    public async Task<Result<PartyLocationSettings>> SaveSettingsAsync(LocationScope scope, PartyLocationSettings settings, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, settings.LocationId))
            {
                return Result<PartyLocationSettings>.Fail(NoAccess);
            }

            if (settings.DefaultLengthMinutes is < 15 or > MaxMinutes)
            {
                return Result<PartyLocationSettings>.Fail("A party must last between 15 minutes and 24 hours.");
            }

            if (settings.EatTimeOffsetMinutes is int eat && (eat < 0 || eat > settings.DefaultLengthMinutes))
            {
                return Result<PartyLocationSettings>.Fail("The eating time must fall within the party.");
            }

            if (settings.LaserTagOffsetMinutes is int laser && (laser < 0 || laser > settings.DefaultLengthMinutes))
            {
                return Result<PartyLocationSettings>.Fail("The laser tag time must fall within the party.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyLocationSettings? existing = await ctx.PartyLocationSettings
                .TagWith("Existing party settings for the location, tracked for the save")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == settings.LocationId);

            if (existing is null)
            {
                existing = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = settings.LocationId };
                ctx.PartyLocationSettings.Add(existing);
            }

            existing.DefaultLengthMinutes = settings.DefaultLengthMinutes;
            existing.EatTimeOffsetMinutes = settings.EatTimeOffsetMinutes;
            existing.LaserTagOffsetMinutes = settings.LaserTagOffsetMinutes;
            existing.UpdateDate = DateTime.UtcNow;
            existing.UpdatedByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<PartyLocationSettings>.Ok(existing);
        }
        catch (Exception ex)
        {
            return Result<PartyLocationSettings>.Fail($"Failed to save party settings: {ex.Message}");
        }
    }

    public async Task<Result<PartyPageSettings>> SavePageSettingsAsync(LocationScope scope, int locationId, PartyPageSettings page, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<PartyPageSettings>.Fail(NoAccess);
            }

            string? phone = Trimmed(page.Phone);
            string? address = Trimmed(page.Address);
            string? bring = Trimmed(page.WhatToBring);

            if (page.ChangesDaysBefore is < 0 or > PartyPageRules.MaxDaysBefore)
            {
                return Result<PartyPageSettings>.Fail($"Choose between 0 and {PartyPageRules.MaxDaysBefore} days before the party.");
            }

            if (phone?.Length > 30 || address?.Length > 300 || bring?.Length > 300)
            {
                return Result<PartyPageSettings>.Fail("Keep the phone number under 30 characters, and the address and what to bring under 300.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyLocationSettings? settings = await ctx.PartyLocationSettings
                .TagWith("A location's party settings, tracked to change what its party pages say")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            if (settings is null)
            {
                settings = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = locationId };
                ctx.PartyLocationSettings.Add(settings);
            }

            settings.ParentChangesDaysBefore = page.ChangesDaysBefore;
            settings.VenuePhone = phone;
            settings.VenueAddress = address;
            settings.WhatToBring = bring;
            settings.UpdateDate = DateTime.UtcNow;
            settings.UpdatedByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<PartyPageSettings>.Ok(new PartyPageSettings(page.ChangesDaysBefore, phone, address, bring));
        }
        catch (Exception ex)
        {
            return Result<PartyPageSettings>.Fail($"Failed to save the parent page settings: {ex.Message}");
        }
    }

    public async Task<Result<PartyLaserSettings>> SaveLaserSettingsAsync(LocationScope scope, int locationId, PartyLaserSettings laser, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<PartyLaserSettings>.Fail(NoAccess);
            }

            string words = string.Join(", ", PartyRoomRules.ParseWords(laser.Words));

            if (words.Length > PartyLocationSettings.LaserPartyWordsMaxLength)
            {
                return Result<PartyLaserSettings>.Fail($"Keep the words under {PartyLocationSettings.LaserPartyWordsMaxLength} characters.");
            }

            if (laser.GamesPerParty is < 1 or > PartyLocationSettings.MaxLaserGamesPerParty)
            {
                return Result<PartyLaserSettings>.Fail($"Choose between 1 and {PartyLocationSettings.MaxLaserGamesPerParty} games per party.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyLocationSettings? settings = await ctx.PartyLocationSettings
                .TagWith("A location's party settings, tracked to change which parties play laser tag")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.LocationId == locationId);

            if (settings is null)
            {
                settings = new PartyLocationSettings { Id = Guid.NewGuid(), LocationId = locationId };
                ctx.PartyLocationSettings.Add(settings);
            }

            // Only games that finish from now on: nobody asked for the ones already played.
            if (laser.AddAutomatically && !settings.AddLaserGamesAutomatically)
            {
                settings.LaserGamesAddedUntilUtc = DateTime.UtcNow;
            }

            settings.LaserPartyWords = Trimmed(words);
            settings.LaserGamesPerParty = laser.GamesPerParty;
            settings.AddLaserGamesAutomatically = laser.AddAutomatically;
            settings.UpdateDate = DateTime.UtcNow;
            settings.UpdatedByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<PartyLaserSettings>.Ok(PartyLaserSettings.From(settings));
        }
        catch (Exception ex)
        {
            return Result<PartyLaserSettings>.Fail($"Failed to save the laser tag settings: {ex.Message}");
        }
    }

    public async Task<Result<List<PartyLaserType>>> GetLaserPartyTypesAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<PartyLaserType>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<string> types = await ctx.PartyBookings
                .AsNoTracking()
                .TagWith("Most used party types at a location, to show which of them play laser tag")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.HireKind == null && x.PartyType != string.Empty)
                .GroupBy(x => x.PartyType)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => g.Key)
                .Take(20)
                .ToListAsync();

            IReadOnlyList<PartyRoomPick> rules = (await PartyRoomAssigner.LoadSetupAsync(ctx, locationId, CancellationToken.None))?.Rules ?? [];

            return Result<List<PartyLaserType>>.Ok(
            [
                .. types.Select(x => new PartyLaserType(x, null, PartyRoomRules.GivesWholeVenue(x, null, rules))),
                .. System.Enum.GetValues<PrivateHireKind>().Select(x => new PartyLaserType($"Private hire: {x.Label()}", x,
                    x != PrivateHireKind.PlayOnly || PartyRoomRules.GivesWholeVenue(string.Empty, x, rules)))
            ]);
        }
        catch (Exception ex)
        {
            return Result<List<PartyLaserType>>.Fail($"Failed to load the types of party: {ex.Message}");
        }
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<Result<List<PartyMenuItem>>> GetMenuAsync(LocationScope scope, int locationId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<PartyMenuItem>>.Fail(NoAccess);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<PartyMenuItem> items = await ctx.PartyMenuItems
                .AsNoTracking()
                .TagWith("Active party menu items at a location in menu order")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.IsActive)
                .OrderBy(x => x.Kind)
                .ThenBy(x => x.SortOrder)
                .ThenBy(x => x.Name)
                .ToListAsync();

            return Result<List<PartyMenuItem>>.Ok(items);
        }
        catch (Exception ex)
        {
            return Result<List<PartyMenuItem>>.Fail($"Failed to load the party menu: {ex.Message}");
        }
    }

    public async Task<Result<PartyMenuItem>> SaveMenuItemAsync(LocationScope scope, PartyMenuItem item, string actingUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, item.LocationId))
            {
                return Result<PartyMenuItem>.Fail(NoAccess);
            }

            string name = item.Name?.Trim() ?? string.Empty;

            if (name.Length == 0)
            {
                return Result<PartyMenuItem>.Fail("Enter a name for the menu item.");
            }

            string? description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description.Trim();
            string? allergens = string.IsNullOrWhiteSpace(item.AllergenText) ? null : item.AllergenText.Trim();

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyMenuItem saved;

            if (item.Id == Guid.Empty)
            {
                int nextSort = await ctx.PartyMenuItems
                    .TagWith("Highest sort order of the location's menu items of this kind, to put a new one last")
                    .TagWithCallSite()
                    .Where(x => x.LocationId == item.LocationId && x.Kind == item.Kind && x.IsActive)
                    .Select(x => (int?)x.SortOrder)
                    .MaxAsync() ?? -1;

                saved = new PartyMenuItem
                {
                    Id = Guid.NewGuid(),
                    LocationId = item.LocationId,
                    Kind = item.Kind,
                    SortOrder = nextSort + 1,
                    CreateDate = DateTime.UtcNow,
                    UpdateByUserId = actingUserId
                };

                ctx.PartyMenuItems.Add(saved);
            }
            else
            {
                PartyMenuItem? existing = await ctx.PartyMenuItems
                    .TagWith("Active party menu item by id, tracked for the save")
                    .TagWithCallSite()
                    .FirstOrDefaultAsync(x => x.Id == item.Id && x.IsActive);

                if (existing is null || existing.LocationId != item.LocationId)
                {
                    return Result<PartyMenuItem>.Fail("Menu item not found.");
                }

                existing.UpdateDate = DateTime.UtcNow;
                existing.UpdateByUserId = actingUserId;
                saved = existing;
            }

            saved.Name = name;
            saved.Description = description;
            saved.AllergenText = allergens;

            await ctx.SaveChangesAsync();

            return Result<PartyMenuItem>.Ok(saved);
        }
        catch (Exception ex)
        {
            return Result<PartyMenuItem>.Fail($"Failed to save the menu item: {ex.Message}");
        }
    }

    public async Task<Result<bool>> RemoveMenuItemAsync(LocationScope scope, Guid itemId, string actingUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyMenuItem? item = await ctx.PartyMenuItems
                .TagWith("Active party menu item by id, tracked so it can be removed")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == itemId && x.IsActive);

            if (item is null)
            {
                return Result<bool>.Fail("Menu item not found.");
            }

            if (!SchedulingAccess.CanManageLocation(scope, item.LocationId))
            {
                return Result<bool>.Fail(NoAccess);
            }

            item.IsActive = false;
            item.UpdateDate = DateTime.UtcNow;
            item.UpdateByUserId = actingUserId;

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to remove the menu item: {ex.Message}");
        }
    }

    public async Task<Result<bool>> MoveMenuItemAsync(LocationScope scope, Guid itemId, int direction)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            PartyMenuItem? item = await ctx.PartyMenuItems
                .TagWith("Active party menu item by id, tracked so it can be moved")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == itemId && x.IsActive);

            if (item is null)
            {
                return Result<bool>.Fail("Menu item not found.");
            }

            if (!SchedulingAccess.CanManageLocation(scope, item.LocationId))
            {
                return Result<bool>.Fail(NoAccess);
            }

            List<PartyMenuItem> siblings = await ctx.PartyMenuItems
                .TagWith("Active menu items of the same kind at the location in order, to renumber after a move")
                .TagWithCallSite()
                .Where(x => x.LocationId == item.LocationId && x.Kind == item.Kind && x.IsActive)
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Name)
                .ToListAsync();

            int index = siblings.FindIndex(x => x.Id == item.Id);
            int target = index + Math.Sign(direction);

            if (target < 0 || target >= siblings.Count)
            {
                return Result<bool>.Ok(false);
            }

            (siblings[index], siblings[target]) = (siblings[target], siblings[index]);

            // Renumber the whole kind, so gaps or duplicate sort orders left by removals can't
            // make a move appear to do nothing.
            for (int i = 0; i < siblings.Count; i++)
            {
                siblings[i].SortOrder = i;
            }

            await ctx.SaveChangesAsync();

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            return Result<bool>.Fail($"Failed to move the menu item: {ex.Message}");
        }
    }
}
