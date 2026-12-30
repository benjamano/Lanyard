using System.ComponentModel;
using System.Security.Claims;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Files;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyRoomInfo(Guid Id, string Name, [property: Description("The most children automatic rooms put in it. Null is no limit.")] int? HoldsUpTo);

public record PartyRoomSizePreview([property: Description("Parties already booked that would change room. Empty when nobody would.")] List<PartyRoomChangeInfo> Changes);

public record UnlistedRoomInfo(string Name, int Bookings);

public record PartyMenuItemInfo(Guid Id, string Kind, string Name, string? Description, string? Allergens);

public record PartyStaffingRuleInfo(Guid Id, string AppliesTo, string? PartyType, string? PrivateHireKind, Guid PositionId, string? Position, int Staff);

public record PartyLaserTypeInfo(
    string Name, [property: Description("None, Suggested (staff add its games) or Automatic.")] string Games, [property: Description("It has the arena to itself, so every game while it's here is its own.")] bool HasArena);

public record PartyLaserSetup(
    [property: Description("A party plays laser tag when its type has one of these, separated by commas. Null is every type.")] string? Words,
    [property: Description("Games for each party sharing the arena.")] int GamesPerParty,
    bool AddGamesAutomatically,
    [property: Description("What that means for each type of party booked here.")] List<PartyLaserTypeInfo> Types);

public record PartySetup(
    int LocationId, int LengthMinutes, int? EatAfterMinutes, int? LaserTagAfterMinutes, List<PartyRoomInfo> Rooms,
    [property: Description("Rooms written on bookings that aren't in the list.")] List<UnlistedRoomInfo> RoomsNotListed,
    List<PartyMenuItemInfo> Menu, List<PartyStaffingRuleInfo> Staffing, bool ShowNamesOnScreens, bool SayNamesInAnnouncements, PartyLaserSetup LaserTag);

public record PartyPrintoutBox(
    [property: Description("What it prints. lanyard_party_printouts_get lists the ones each printout can have.")] string Shows,
    [property: Description("Millimetres from the left of the artwork.")] double X,
    [property: Description("Millimetres from the top.")] double Y,
    double Width,
    double Height,
    double FontSize = 16,
    [property: Description("0, 90 (reads downwards) or 270 (reads upwards).")] int Rotation = 0,
    [property: Description("Left or Centre")] string Align = "Left",
    [property: Description("Like #222222.")] string Colour = "#222222");

public record PartyPrintout(
    string Printout, bool Saved, Guid? ArtworkFileId, decimal WidthMm, decimal HeightMm, string Font, int VoucherValidMonths, List<PartyPrintoutBox> Boxes, List<string> BoxesCanShow);

public record PartyStaffingWarning(bool RotaNeedsChanging, string? Day, string? Title, string? Detail);

public record PartySetupDone(string Message);

// The Party settings page, and what's done to one party's room, staffing and printouts from the
// diary. The services check the location for each.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Parties)]
public class PartySetupTools(
    IPartyRoomService rooms, IPartySettingsService settings, IPartyStaffingService staffing, IPartyBookingService parties, IPartyDocumentService documents,
    AgentCaller caller, AgentLookups lookups)
{
    [McpServerTool(Name = "lanyard_party_settings_get", Title = "Party settings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How a location's parties are set up: usual times, rooms, menu, how many staff each kind of party needs, where children's names may be used, and which parties play laser tag.")]
    public async Task<PartySetup> GetAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        PartyLocationSettings times = AgentCaller.Unwrap(await settings.GetSettingsAsync(scope, location));
        PartyLaserSettings laser = PartyLaserSettings.From(times);

        return new PartySetup(location, times.DefaultLengthMinutes, times.EatTimeOffsetMinutes, times.LaserTagOffsetMinutes,
            [.. AgentCaller.Unwrap(await rooms.GetRoomsAsync(scope, location)).Select(x => new PartyRoomInfo(x.Id, x.Name, x.MaxChildren))],
            [.. AgentCaller.Unwrap(await rooms.GetUnlistedRoomsAsync(scope, location)).Select(x => new UnlistedRoomInfo(x.Name, x.Bookings))],
            [.. AgentCaller.Unwrap(await settings.GetMenuAsync(scope, location)).Select(x => new PartyMenuItemInfo(x.Id, x.Kind.ToString(), x.Name, x.Description, x.AllergenText))],
            [.. AgentCaller.Unwrap(await staffing.GetRulesAsync(scope, location)).Select(Describe)],
            AgentCaller.Unwrap(await settings.GetShowNamesOnScreensAsync(scope, Company(scope))),
            AgentCaller.Unwrap(await settings.GetSpeakNamesAloudAsync(scope, Company(scope))),
            new PartyLaserSetup(laser.Words, laser.GamesPerParty, laser.AddAutomatically,
                [.. AgentCaller.Unwrap(await settings.GetLaserPartyTypesAsync(scope, location)).Select(x => new PartyLaserTypeInfo(x.Name, PartyLaserRules.Use(x, laser.Words, laser.AddAutomatically).ToString(), x.HasArena))]));
    }

    [McpServerTool(Name = "lanyard_party_settings_set_laser_tag", Title = "Which parties play laser tag", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Which types of party play laser tag at a location, how many games each has, and whether finished games are added to them automatically. Only what you pass is changed. "
        + "Private hires and parties with the whole venue have every game while they're here, whatever the number.")]
    public async Task<PartySetup> SetLaserTagAsync(
        [Description("Words in the party type, separated by commas, like: laser, lazer. An empty string means every type.")] string? words = null,
        [Description("1 to 20, for parties sharing the arena. Staff can always add more by hand.")] int? gamesPerParty = null,
        [Description("Add a finished game to a party by itself, when only one party could have played it.")] bool? addGamesAutomatically = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        PartyLaserSettings saved = PartyLaserSettings.From(AgentCaller.Unwrap(await settings.GetSettingsAsync(scope, location)));
        AgentCaller.Unwrap(await settings.SaveLaserSettingsAsync(scope, location,
            new PartyLaserSettings(words ?? saved.Words, gamesPerParty ?? saved.GamesPerParty, addGamesAutomatically ?? saved.AddAutomatically), await caller.GetUserIdAsync()));

        return await GetAsync(location);
    }

    [McpServerTool(Name = "lanyard_party_settings_set_times", Title = "Usual party times", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the times a new party starts with at a location. Parties already booked don't change. Only what you pass is changed.")]
    public async Task<PartySetup> SetTimesAsync(
        int? lengthMinutes = null,
        [Description("Minutes after the start that they eat. -1 for no usual time.")] int? eatAfterMinutes = null,
        [Description("Minutes after the start that laser tag begins. -1 for no usual time.")] int? laserTagAfterMinutes = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        PartyLocationSettings saved = AgentCaller.Unwrap(await settings.GetSettingsAsync(await caller.GetScopeAsync(), location));
        saved.DefaultLengthMinutes = lengthMinutes ?? saved.DefaultLengthMinutes;
        saved.EatTimeOffsetMinutes = eatAfterMinutes is null ? saved.EatTimeOffsetMinutes : eatAfterMinutes == -1 ? null : eatAfterMinutes;
        saved.LaserTagOffsetMinutes = laserTagAfterMinutes is null ? saved.LaserTagOffsetMinutes : laserTagAfterMinutes == -1 ? null : laserTagAfterMinutes;
        AgentCaller.Unwrap(await settings.SaveSettingsAsync(await caller.GetScopeAsync(), saved, await caller.GetUserIdAsync()));

        return await GetAsync(location);
    }

    [McpServerTool(Name = "lanyard_party_rooms_preview", Title = "Preview a room's size", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Which parties already booked would change room if a room held this many children. Changes nothing.")]
    public async Task<PartyRoomSizePreview> PreviewSizeAsync(Guid roomId, [Description("0 for no limit.")] int holdsUpTo) =>
        new([.. AgentCaller.Unwrap(await rooms.PreviewSizeAsync(await caller.GetScopeAsync(), roomId, holdsUpTo == 0 ? null : holdsUpTo)).Select(PartyRoomChangeInfo.Describe)]);

    [McpServerTool(Name = "lanyard_party_rooms_save", Title = "Add or change a party room", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a room to a location's list, or changes one if you pass its id. A new name also changes the location's bookings, kiosks and automations that name the room. "
        + "With automatic rooms on, how many children it holds decides which parties can be put in it, and a new number can move parties already booked. "
        + "Show the person lanyard_party_rooms_preview first; if it lists any, this only saves with moveBookedParties.")]
    public async Task<PartyRoomInfo> SaveRoomAsync(
        [Description("Needed for a new room. Leave out to keep the name.")] string? name = null,
        [Description("Leave out to add a room.")] Guid? roomId = null,
        [Description("The most children it holds. 0 for no limit. Leave out to keep it as it is.")] int? holdsUpTo = null,
        [Description("The person has seen which parties already booked will change room, and agreed.")] bool moveBookedParties = false,
        [Description("Where to add it. Leave out for your current location.")] int? locationId = null)
    {
        LocationScope scope = await caller.GetScopeAsync();
        string userId = await caller.GetUserIdAsync();
        int? size = holdsUpTo == 0 ? null : holdsUpTo;

        if (roomId is Guid id)
        {
            PartyRoom saved = AgentCaller.Unwrap(await rooms.GetRoomAsync(scope, id));
            size = holdsUpTo is null ? saved.MaxChildren : size;
            name ??= saved.Name;

            if (!moveBookedParties && AgentCaller.Unwrap(await rooms.PreviewSizeAsync(scope, id, size)) is { Count: > 0 } moves)
            {
                throw new ModelContextProtocol.McpException($"Nothing was saved. This would move {moves.Count} booked {(moves.Count == 1 ? "party" : "parties")}. "
                    + "Show the person lanyard_party_rooms_preview, then save again with moveBookedParties if they agree.");
            }
        }

        PartyRoom room = AgentCaller.Unwrap(roomId is Guid existing
            ? await rooms.UpdateRoomAsync(scope, existing, name!, size, userId)
            : await rooms.AddRoomAsync(scope, await caller.ResolveLocationAsync(locationId), name ?? string.Empty, userId, size));

        return new PartyRoomInfo(room.Id, room.Name, room.MaxChildren);
    }

    [McpServerTool(Name = "lanyard_party_rooms_remove", Title = "Remove a party room", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes a room off the list. Parties already in it keep the room's name.")]
    public async Task<PartySetupDone> RemoveRoomAsync(Guid roomId)
    {
        AgentCaller.Unwrap(await rooms.RemoveRoomAsync(await caller.GetScopeAsync(), roomId, await caller.GetUserIdAsync()));

        return new PartySetupDone("Room removed.");
    }

    [McpServerTool(Name = "lanyard_party_rooms_move", Title = "Reorder party rooms", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Moves a room one place up or down the list, which is also the order of the diary's columns.")]
    public async Task<PartySetupDone> MoveRoomAsync(Guid roomId, bool up)
    {
        AgentCaller.Unwrap(await rooms.MoveRoomAsync(await caller.GetScopeAsync(), roomId, up ? -1 : 1, await caller.GetUserIdAsync()));

        return new PartySetupDone("Room moved.");
    }

    [McpServerTool(Name = "lanyard_party_menu_save", Title = "Add or change a menu item", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds something to a location's party menu, or changes it if you pass its id. The allergens are printed on the food sheets exactly as written, so only use wording the person gave you.")]
    public async Task<PartyMenuItemInfo> SaveMenuItemAsync(
        [Description("Leave out to add an item.")] Guid? itemId = null,
        [Description("HotMain, HotSide, Sandwich or ColdExtra. Needed when adding; it can't be changed afterwards.")] string? kind = null,
        string? name = null,
        [Description("Printed next to a hot meal, such as: with chips. An empty string clears it.")] string? description = null,
        [Description("Such as: Contains: Gluten, Soya. An empty string clears it.")] string? allergens = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        PartyMenuItem item;

        if (itemId is Guid id)
        {
            item = AgentCaller.Unwrap(await settings.GetMenuAsync(scope, location)).FirstOrDefault(x => x.Id == id) ?? throw new McpException("That isn't on this location's menu.");

            if (kind is not null && AgentCaller.ParseEnum<PartyMenuItemKind>(kind, nameof(kind)) != item.Kind)
            {
                throw new McpException("An item's kind can't be changed. Remove it and add it again.");
            }
        }
        else
        {
            item = new PartyMenuItem { LocationId = location, Kind = AgentCaller.ParseEnum<PartyMenuItemKind>(kind ?? throw new McpException("Say what kind of item it is."), nameof(kind)) };
        }

        item.Name = name ?? item.Name;
        item.Description = AgentText.Change(description, item.Description);
        item.AllergenText = AgentText.Change(allergens, item.AllergenText);
        PartyMenuItem saved = AgentCaller.Unwrap(await settings.SaveMenuItemAsync(scope, item, await caller.GetUserIdAsync()));

        return new PartyMenuItemInfo(saved.Id, saved.Kind.ToString(), saved.Name, saved.Description, saved.AllergenText);
    }

    [McpServerTool(Name = "lanyard_party_menu_remove", Title = "Remove a menu item", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes something off the party menu, so new food sheets don't print it.")]
    public async Task<PartySetupDone> RemoveMenuItemAsync(Guid itemId)
    {
        AgentCaller.Unwrap(await settings.RemoveMenuItemAsync(await caller.GetScopeAsync(), itemId, await caller.GetUserIdAsync()));

        return new PartySetupDone("Menu item removed.");
    }

    [McpServerTool(Name = "lanyard_party_menu_move", Title = "Reorder the party menu", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Moves a menu item one place up or down among the others of its kind.")]
    public async Task<PartySetupDone> MoveMenuItemAsync(Guid itemId, bool up)
    {
        AgentCaller.Unwrap(await settings.MoveMenuItemAsync(await caller.GetScopeAsync(), itemId, up ? -1 : 1));

        return new PartySetupDone("Menu item moved.");
    }

    [McpServerTool(Name = "lanyard_party_staffing_save", Title = "How many staff a party needs", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets how many staff in a position each party of a kind needs, which Auto-build uses for the rota. Changes a line if you pass its id. Days with a rota already built may be flagged to managers as out of date.")]
    public async Task<PartyStaffingRuleInfo> SaveStaffingAsync(
        [Description("Leave out to add a line.")] Guid? ruleId = null,
        Guid? positionId = null,
        int? staff = null,
        [Description("The party type it's for. Leave out when adding, or pass an empty string, for every type without its own line.")] string? partyType = null,
        [Description("PlayOnly, LaserTagAndPlay or LaserTagOnly, for private hires instead of children's parties. An empty string clears it.")] string? privateHireKind = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        if (!string.IsNullOrWhiteSpace(partyType) && !string.IsNullOrWhiteSpace(privateHireKind))
        {
            throw new McpException("A line is for a party type or a kind of private hire, not both.");
        }

        int location = await caller.ResolveLocationAsync(locationId);
        LocationScope scope = await caller.GetScopeAsync();
        PartyStaffingRule rule = ruleId is Guid id
            ? AgentCaller.Unwrap(await staffing.GetRulesAsync(scope, location)).FirstOrDefault(x => x.Id == id) ?? throw new McpException("That isn't one of this location's staffing lines.")
            : new PartyStaffingRule { CompanyId = Company(scope), LocationId = location, StaffPositionId = positionId ?? throw new McpException("Say which position.") };

        rule.StaffPositionId = positionId ?? rule.StaffPositionId;
        rule.StaffCount = staff ?? rule.StaffCount;
        rule.PartyType = AgentText.Change(partyType, rule.PartyType);

        // Giving one means the line is no longer for the other.
        if (!string.IsNullOrWhiteSpace(privateHireKind))
        {
            rule.HireKind = AgentCaller.ParseEnum<PrivateHireKind>(privateHireKind, nameof(privateHireKind));
            rule.PartyType = null;
        }
        else if (privateHireKind is not null || partyType is not null)
        {
            rule.HireKind = null;
        }

        return Describe(AgentCaller.Unwrap(await staffing.SaveRuleAsync(scope, rule, await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_party_staffing_remove", Title = "Remove a party staffing line", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops Auto-build adding these staff for parties. Shifts it already added stay on the rota.")]
    public async Task<PartySetupDone> RemoveStaffingAsync(Guid ruleId)
    {
        AgentCaller.Unwrap(await staffing.RemoveRuleAsync(await caller.GetScopeAsync(), ruleId, await caller.GetUserIdAsync()));

        return new PartySetupDone("Staffing line removed.");
    }

    [McpServerTool(Name = "lanyard_parties_set_room", Title = "Put a party in a room", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Puts a party in a room, or takes it out of one, and changes nothing else about it. A party the location's room rules give the whole venue can't be put in a room. A room that's too small for the party is allowed, and the answer says so.")]
    public async Task<PartySetupDone> SetRoomAsync(Guid partyId, [Description("The room's name. Leave out for no room.")] string? room = null)
    {
        LocationScope scope = await caller.GetScopeAsync();
        PartyBooking booking = AgentCaller.Unwrap(await parties.SetRoomAsync(scope, partyId, PartyRooms.Normalise(room), await caller.GetUserIdAsync()));

        if (booking.TakesWholeVenue || booking.Room is null)
        {
            return new PartySetupDone($"{booking.DisplayName} has {(booking.TakesWholeVenue ? "the whole venue" : "no room")}.");
        }

        int? holds = AgentCaller.Unwrap(await rooms.GetRoomsAsync(scope, booking.LocationId)).FirstOrDefault(x => PartyRooms.Matches(x.Name, booking.Room))?.MaxChildren;

        return new PartySetupDone($"{booking.DisplayName} is in {booking.Room}."
            + (booking.ExpectedChildren > holds ? $" It only holds up to {holds} children, and {booking.ExpectedChildren} are coming." : null));
    }

    [McpServerTool(Name = "lanyard_parties_staffing_check", Title = "Does a party's rota need changing", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether the rota for a party's day was built before the parties on it changed, so it may have the wrong number of staff.")]
    public async Task<PartyStaffingWarning> StaffingCheckAsync(Guid partyId) =>
        AgentCaller.Unwrap(await parties.GetStaffingAlertAsync(await caller.GetScopeAsync(), partyId)) is PartyStaffingAlertView alert
            ? new PartyStaffingWarning(true, AgentText.Date(alert.Day), alert.Title, alert.Detail)
            : new PartyStaffingWarning(false, null, null, null);

    [McpServerTool(Name = "lanyard_parties_print", Title = "A party's printouts", ReadOnly = true, OpenWorld = false)]
    [Description("A PDF to print for a party. It has the child's name on it. A food sheet says allergies were given but not what they are, so for the kitchen the person must print it from Lanyard. A voucher is signed with your name.")]
    public async Task<List<ContentBlock>> PrintAsync(
        Guid partyId, [Description("ReservedCard, FoodSheet, Voucher, FeedbackForm, or Pack for all of them. For laser tag certificates use lanyard_party_certificate.")] string printout, CancellationToken cancellationToken)
    {
        string userId = await caller.GetUserIdAsync();
        PartyDocument document = AgentCaller.Unwrap(await documents.BuildAsync(
            await caller.GetScopeAsync(), partyId, AgentCaller.ParseEnum<PartyDocumentType>(printout, nameof(printout)), (await lookups.GetNamesAsync()).GetValueOrDefault(userId), hideAllergies: true, cancellationToken));

        return AgentFile.From(document.FileName, "application/pdf", document.Pdf);
    }

    internal static int Company(LocationScope scope) => scope.CompanyId ?? throw new McpException("Your key isn't for a company.");

    private static PartyStaffingRuleInfo Describe(PartyStaffingRule x) => new(x.Id,
        x.HireKind is PrivateHireKind kind ? $"{kind.Label()} private hires" : x.PartyType is null ? "Every other party" : $"{x.PartyType} parties",
        x.PartyType, x.HireKind?.ToString(), x.StaffPositionId, x.StaffPosition?.Name, x.StaffCount);
}

// The two switches on Party settings only an Admin can change.
[McpServerToolType]
[Authorize(Roles = "Admin")]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyNameTools(IPartySettingsService settings, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_party_settings_set_names", Title = "Where children's names are used", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether the birthday child's first name can be shown on venue screens, or said in announcements, at every location in the company. Members of the public will see or hear it.")]
    public async Task<PartySetupDone> SetNamesAsync(bool? showOnScreens = null, bool? sayInAnnouncements = null)
    {
        LocationScope scope = await caller.GetScopeAsync();
        int company = PartySetupTools.Company(scope);
        string userId = await caller.GetUserIdAsync();

        if (showOnScreens is null && sayInAnnouncements is null)
        {
            throw new McpException("Say what to change.");
        }

        if (showOnScreens is bool show)
        {
            AgentCaller.Unwrap(await settings.SetShowNamesOnScreensAsync(scope, company, show, userId));
        }

        if (sayInAnnouncements is bool say)
        {
            AgentCaller.Unwrap(await settings.SetSpeakNamesAloudAsync(scope, company, say, userId));
        }

        return new PartySetupDone("Saved.");
    }
}

// The Printouts page: the company's own artwork and what's printed on it.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.Parties)]
public class PartyPrintoutTools(IPartyTemplateService templates, IPartyDocumentService documents, IFileLibraryService library, AgentCaller caller, AgentLookups lookups)
{
    private const string Which = "Voucher, FeedbackForm, ReservedCard or LaserCertificate";

    [McpServerTool(Name = "lanyard_party_printouts_get", Title = "How a printout is set up", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The artwork, size and boxes of a party voucher, feedback form, reserved card or laser tag certificate. All locations share them.")]
    public async Task<PartyPrintout> GetAsync([Description(Which)] string printout) => Describe(await LoadAsync(Read(printout)));

    [McpServerTool(Name = "lanyard_party_printouts_update", Title = "Change a printout", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes a printout for every location. Only what you pass is changed; the boxes are replaced whole. Use lanyard_party_printouts_preview to check it.")]
    public async Task<PartyPrintout> UpdateAsync(
        ClaimsPrincipal user,
        CancellationToken cancellationToken,
        [Description(Which)] string printout,
        [Description("A picture in Files. An empty string goes back to no artwork.")] string? artworkFileId = null,
        decimal? widthMm = null,
        decimal? heightMm = null,
        [Description("Standard or Handwritten")] string? font = null,
        [Description("Months a voucher lasts, 1 to 60.")] int? voucherValidMonths = null,
        PartyPrintoutBox[]? boxes = null)
    {
        PartyDocumentTemplate template = await LoadAsync(Read(printout));
        Guid? artwork = AgentText.ChangeId(artworkFileId, template.ArtworkFileId, nameof(artworkFileId));

        // The service takes any file id, so check it's one they could have picked.
        if (artwork is Guid file && artwork != template.ArtworkFileId
            && AgentCaller.Unwrap(await library.GetFileAsync(file, FileTools.SharedOnly(user), cancellationToken)).TypeGroup != FileTypeGroup.Image)
        {
            throw new McpException("The artwork must be a picture.");
        }

        template.ArtworkFileId = artwork;
        template.WidthMm = widthMm ?? template.WidthMm;
        template.HeightMm = heightMm ?? template.HeightMm;
        template.Font = font is null ? template.Font : AgentCaller.ParseEnum<PartyTemplateFont>(font, nameof(font));
        template.VoucherValidityMonths = voucherValidMonths ?? template.VoucherValidityMonths;
        template.FieldsJson = boxes is null ? template.FieldsJson : PartyTemplateFields.Serialize(boxes.Select(x => new PartyTemplateField
        {
            Kind = AgentCaller.ParseEnum<PartyTemplateFieldKind>(x.Shows, "shows"),
            XMm = x.X,
            YMm = x.Y,
            WidthMm = x.Width,
            HeightMm = x.Height,
            FontSize = x.FontSize,
            Rotation = x.Rotation,
            Align = AgentCaller.ParseEnum<PartyTextAlign>(x.Align, "align"),
            ColourHex = x.Colour
        }));

        return Describe(AgentCaller.Unwrap(await templates.SaveTemplateAsync(await caller.GetScopeAsync(), template, await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_party_printouts_preview", Title = "Preview a printout", ReadOnly = true, OpenWorld = false)]
    [Description("A PDF of a printout as it's saved now, filled in with a made-up party.")]
    public async Task<List<ContentBlock>> PreviewAsync([Description(Which)] string printout, CancellationToken cancellationToken)
    {
        LocationScope scope = await caller.GetScopeAsync();
        string? name = (await lookups.GetNamesAsync()).GetValueOrDefault(await caller.GetUserIdAsync());
        PartyDocument document = AgentCaller.Unwrap(await documents.BuildPreviewAsync(scope, PartySetupTools.Company(scope), Read(printout), name, cancellationToken));

        return AgentFile.From(document.FileName, "application/pdf", document.Pdf);
    }

    private static PartyArtworkDocument Read(string printout) => AgentCaller.ParseEnum<PartyArtworkDocument>(printout, nameof(printout));

    private async Task<PartyDocumentTemplate> LoadAsync(PartyArtworkDocument document)
    {
        LocationScope scope = await caller.GetScopeAsync();

        return AgentCaller.Unwrap(await templates.GetTemplateAsync(scope, PartySetupTools.Company(scope), document));
    }

    private static PartyPrintout Describe(PartyDocumentTemplate x) => new(x.Document.ToString(), x.Id != Guid.Empty, x.ArtworkFileId, x.WidthMm, x.HeightMm, x.Font.ToString(), x.VoucherValidityMonths,
        [.. PartyTemplateFields.Parse(x.FieldsJson).Select(f => new PartyPrintoutBox(f.Kind.ToString(), f.XMm, f.YMm, f.WidthMm, f.HeightMm, f.FontSize, f.Rotation, f.Align.ToString(), f.ColourHex))],
        [.. PartyTemplateFields.AllowedKinds(x.Document).Select(k => k.ToString())]);
}
