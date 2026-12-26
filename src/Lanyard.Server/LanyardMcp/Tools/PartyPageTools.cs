using System.ComponentModel;
using Lanyard.Application.Services.Email;
using Lanyard.Application.Services.Parties;
using Lanyard.Infrastructure.DTO.Parties;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record PartyPageInfo(
    bool HasLink, string? SentAt, string? SentBy, string? ConfirmedAt, int? Children, int? BookedChildren, int? Adults, int? BookedAdults,
    [property: Description("Whether the parent gave any. Agents can't read what they are: the person has to look in Lanyard.")] bool AllergiesGiven);

public record PartyPageLink(
    string ParentPage, string ChangesCloseAt,
    [property: Description("If true, the page only shows the party and the parent has to ring to change anything.")] bool ChangesClosed);

public record PartyPageSetup(
    int LocationId, [property: Description("A parent can change their answers until 18:00 this many days before the party.")] int ChangesCloseDaysBefore,
    string? Phone, string? Address, string? WhatToBring);

// The Parent page card on a party and the Parent page section of Party settings.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
[RequiresFeature(CompanyFeature.PartyPages)]
public class PartyPageTools(IPartyPageService pages, IPartySettingsService settings, IOptions<EmailOptions> email, IHttpContextAccessor http, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_party_page_get", Title = "What the parent confirmed", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether a party's parent has been sent their page, and the numbers they confirmed.")]
    public async Task<PartyPageInfo> GetAsync(Guid partyId)
    {
        PartyLinkView? link = AgentCaller.Unwrap(await pages.GetLinkAsync(await caller.GetScopeAsync(), partyId));

        return link is null
            ? new PartyPageInfo(false, null, null, null, null, null, null, null, false)
            : new PartyPageInfo(true, AgentText.DateAndTime(link.SentUtc), link.SentByName, AgentText.DateAndTime(link.ConfirmedUtc), link.Children, link.BookedChildren,
                link.Adults, link.BookedAdults, link.AllergiesGiven);
    }

    [McpServerTool(Name = "lanyard_party_page_link", Title = "Get the link to a party's parent page", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The private link for the parent who booked, recorded as sent now. It doesn't message them: the person has to send it. "
        + "Anyone with it can see the child's first name and change the numbers and allergies, so give it only to the person who asked.")]
    public async Task<PartyPageLink> LinkAsync(Guid partyId)
    {
        PartyLinkView link = AgentCaller.Unwrap(await pages.SendLinkAsync(await caller.GetScopeAsync(), partyId, await caller.GetUserIdAsync()));

        HttpRequest? request = http.HttpContext?.Request;
        string site = string.IsNullOrWhiteSpace(email.Value.PublicBaseUrl) && request is not null ? $"{request.Scheme}://{request.Host}" : email.Value.PublicBaseUrl.TrimEnd('/');

        return new PartyPageLink($"{site}{PartyPageRules.ParentPath(link.ParentToken)}", AgentText.DateAndTime(link.ChangesCloseUtc)!, link.IsLocked);
    }

    [McpServerTool(Name = "lanyard_party_page_turn_off", Title = "Turn off a party's link", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops the parent page and every invitation sent for the party. Those links never work again; a new one can be made. The numbers and allergies stay on the party.")]
    public async Task<PartySetupDone> TurnOffAsync(Guid partyId)
    {
        AgentCaller.Unwrap(await pages.TurnOffAsync(await caller.GetScopeAsync(), partyId, await caller.GetUserIdAsync()));

        return new PartySetupDone("Link turned off.");
    }

    [McpServerTool(Name = "lanyard_party_page_settings", Title = "Parent page settings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What a location's parent pages and invitations say about the venue, and when a parent's changes close.")]
    public async Task<PartyPageSetup> GetSettingsAsync([Description("Leave out for your current location.")] int? locationId = null)
    {
        int location = await caller.ResolveLocationAsync(locationId);
        PartyLocationSettings saved = AgentCaller.Unwrap(await settings.GetSettingsAsync(await caller.GetScopeAsync(), location));

        return new PartyPageSetup(location, saved.ParentChangesDaysBefore, saved.VenuePhone, saved.VenueAddress, saved.WhatToBring);
    }

    [McpServerTool(Name = "lanyard_party_page_settings_update", Title = "Change the parent page settings", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes what a location's parent pages and invitations say. Parents and guests see it straight away. Only what you pass is changed; an empty string clears a text.")]
    public async Task<PartyPageSetup> UpdateSettingsAsync(
        [Description("0 to 14. Changes close at 18:00 this many days before, or when the party starts for 0.")] int? changesCloseDaysBefore = null,
        string? phone = null,
        string? address = null,
        [Description("Shown on the invitation, such as: Please bring socks.")] string? whatToBring = null,
        [Description("Leave out for your current location.")] int? locationId = null)
    {
        if (changesCloseDaysBefore is null && phone is null && address is null && whatToBring is null)
        {
            throw new McpException("Say what to change.");
        }

        PartyPageSetup now = await GetSettingsAsync(locationId);
        PartyPageSettings changed = new(changesCloseDaysBefore ?? now.ChangesCloseDaysBefore, phone ?? now.Phone, address ?? now.Address, whatToBring ?? now.WhatToBring);
        AgentCaller.Unwrap(await settings.SavePageSettingsAsync(await caller.GetScopeAsync(), now.LocationId, changed, await caller.GetUserIdAsync()));

        return await GetSettingsAsync(now.LocationId);
    }
}
