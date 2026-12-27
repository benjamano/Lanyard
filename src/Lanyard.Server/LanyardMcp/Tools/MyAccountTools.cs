using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Authentication;
using Lanyard.Application.Services.Gdpr;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Application.Services.Themes;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record MyAccount(
    string? FirstName, string? LastName, string? UserName, string? Email, bool TwentyFourHourClock, bool SeasonalThemes, bool TwoFactorOn, bool TwoFactorRequired, string? AskedForDeletionOn);

public record PasskeyInfo(string Id, string Name, string AddedOn);

public record CalendarLinkStatus(bool HasLink, string? MadeOn, string? LastUsed);

// The account page. Passwords, two-factor and adding a passkey need something only the person has,
// so they stay there.
[McpServerToolType]
[Authorize]
public class MyAccountTools(
    ISecurityService security, ISeasonalThemeService themes, IPasskeyService passkeys, IAccountDeletionService deletion, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_my_account_get", Title = "My account", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Your user's own account details.")]
    public async Task<MyAccount> GetAsync()
    {
        UserProfile x = AgentCaller.Unwrap(await security.GetCurrentUserProfileAsync());
        TwoFactorStatusDto twoFactor = AgentCaller.Unwrap(await security.GetTwoFactorStatusAsync());

        return new MyAccount(x.FirstName, x.LastName, x.UserName, x.Email, x.PreferredCulture != "en-US",
            AgentCaller.Unwrap(await themes.GetUserOptInAsync(x.Id)), twoFactor.IsEnabled, twoFactor.IsRequiredByCompany, ToolFormat.OptionalDate(x.AccountDeletionRequestedUtc));
    }

    [McpServerTool(Name = "lanyard_my_account_update", Title = "Change my account", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes your user's own details. Only what you pass is changed. A device they're already using keeps its clock format.")]
    public async Task<MyAccount> UpdateAsync(
        string? firstName = null, string? lastName = null, bool? twentyFourHourClock = null, [Description("Whether they see seasonal decorations.")] bool? seasonalThemes = null)
    {
        if (firstName is not null || lastName is not null || twentyFourHourClock is not null)
        {
            UserProfile person = AgentCaller.Unwrap(await security.GetCurrentUserProfileAsync());
            person.FirstName = PeopleTools.Required(firstName, person.FirstName, nameof(firstName));
            person.LastName = PeopleTools.Required(lastName, person.LastName, nameof(lastName));
            person.PreferredCulture = twentyFourHourClock is bool on ? (on ? "en-GB" : "en-US") : person.PreferredCulture;
            AgentCaller.Unwrap(await security.UpdateUserProfileAsync(person));
        }

        if (seasonalThemes is bool show)
        {
            AgentCaller.Unwrap(await themes.SetUserOptInAsync(await caller.GetUserIdAsync(), show));
        }

        return await GetAsync();
    }

    [McpServerTool(Name = "lanyard_my_passkeys_list", Title = "My passkeys", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The passkeys your user can sign in with. A new one is added on their own device.")]
    public async Task<List<PasskeyInfo>> PasskeysAsync() =>
        [.. AgentCaller.Unwrap(await passkeys.GetMyPasskeysAsync()).Select(x => new PasskeyInfo(x.Id, x.Name, ToolFormat.Date(x.CreatedAt.UtcDateTime)))];

    [McpServerTool(Name = "lanyard_my_passkeys_remove", Title = "Remove my passkey", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Removes one of your user's passkeys, so it can't be used to sign in.")]
    public async Task<bool> RemovePasskeyAsync([Description("From lanyard_my_passkeys_list.")] string passkeyId) =>
        AgentCaller.Unwrap(await passkeys.RemoveMyPasskeyAsync(passkeyId));

    [McpServerTool(Name = "lanyard_my_account_request_deletion", Title = "Ask for my account to be deleted", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Asks for your user's own account to be deleted, or takes the request back. An Admin approves it. Only do this when your user has clearly asked for it.")]
    public async Task<MyAccount> RequestDeletionAsync([Description("true to ask, false to take the request back.")] bool requested)
    {
        if (requested)
        {
            AgentCaller.Unwrap(await deletion.RequestAsync());
        }
        else
        {
            AgentCaller.Unwrap(await deletion.CancelAsync());
        }

        return await GetAsync();
    }
}

// The PIN card of the account page: for the clock-in tablet, and for kiosks staff sign in on.
[McpServerToolType]
[Authorize]
public class MyPinTools(IClockInPinService pins, IKioskSignInService kiosks, AgentLookups lookups, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_my_pin_status", Title = "Whether I have a clock-in PIN", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether your user has a clock-in PIN. The PIN itself can't be read.")]
    public async Task<PinStatus> PinAsync()
    {
        await RequireUseAsync();

        return TimesheetTools.Describe(AgentCaller.Unwrap(await pins.GetStatusAsync(await caller.GetUserIdAsync())));
    }

    [McpServerTool(Name = "lanyard_my_pin_set", Title = "Set or remove my clock-in PIN", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sets the PIN your user clocks in with on the venue's tablet and signs in with on its kiosks, or removes it.")]
    public async Task<PinStatus> SetPinAsync([Description("4 to 6 digits. An empty string removes the PIN.")] string pin)
    {
        await RequireUseAsync();
        string userId = await caller.GetUserIdAsync();
        AgentCaller.Unwrap(string.IsNullOrWhiteSpace(pin) ? await pins.ClearOwnPinAsync(userId) : await pins.SetOwnPinAsync(userId, pin));

        return await PinAsync();
    }

    private async Task RequireUseAsync()
    {
        if (!await lookups.IsFeatureOnAsync(CompanyFeature.StaffScheduling) && !AgentCaller.Unwrap(await kiosks.AreKioskPinsUsedAsync()))
        {
            throw new McpException("Your company doesn't use PINs: staff scheduling is off and no kiosk asks for one.");
        }
    }
}

// The calendar card of the account page, for companies that use the rota.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.StaffScheduling)]
public class MyCalendarTools(ICalendarFeedService calendar, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_my_calendar_link_status", Title = "My calendar link", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether your user has a link that puts their shifts in a calendar app. The link is private, so it's made and copied on their account page.")]
    public async Task<CalendarLinkStatus> CalendarAsync()
    {
        CalendarFeedStatus x = AgentCaller.Unwrap(await calendar.GetStatusAsync(await caller.GetUserIdAsync(), await caller.GetCompanyIdAsync()));

        return new CalendarLinkStatus(x.HasFeed, ToolFormat.OptionalDate(x.CreateDate), ToolFormat.OptionalDateTime(x.LastAccessUtc));
    }

    [McpServerTool(Name = "lanyard_my_calendar_link_remove", Title = "Remove my calendar link", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops your user's calendar link working. Calendars that use it stop updating.")]
    public async Task<bool> RemoveCalendarAsync() =>
        AgentCaller.Unwrap(await calendar.RevokeAsync(await caller.GetUserIdAsync(), await caller.GetCompanyIdAsync()));
}
