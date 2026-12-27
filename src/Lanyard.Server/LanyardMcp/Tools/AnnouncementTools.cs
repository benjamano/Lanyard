using System.ComponentModel;
using Lanyard.Application.Services;
using Lanyard.Application.Services.Announcements;
using Lanyard.Application.Services.Locations;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record AnnouncementInfo(Guid Id, string Title, string Body, bool Pinned, bool ShowOnCustomerScreens, int? LocationId, string? Location, string Posted, string? LastDay, bool Expired);

public record AnnouncementList(List<AnnouncementInfo> Announcements);

public record AnnouncementSaved(AnnouncementInfo Announcement, string Message);

public record AnnouncementDone(string Message);

// What staff see: the announcements widget, which anyone can have on their home screen.
[McpServerToolType]
[Authorize]
[RequiresFeature(CompanyFeature.Announcements)]
public class AnnouncementTools(IAnnouncementService announcements, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_announcements_current", Title = "Current announcements", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The announcements showing at your location now, pinned ones first.")]
    public async Task<AnnouncementList> CurrentAsync() => new([.. AgentCaller.Unwrap(await announcements.GetActiveAnnouncementsAsync(
        await caller.GetScopeAsync(), AnnouncementsWidget.MaxSupportedItems)).Select(Describe)]);

    // The day is worked out the way AddEditAnnouncementDialog does, so both show the same one.
    internal static AnnouncementInfo Describe(Announcement x) => new(
        x.Id, x.Title, x.Body, x.IsPinned, x.ShowOnCustomerScreens, x.LocationId, x.Location?.GetDisplayName(), AgentText.Date(x.CreateDate),
        x.ExpiryDate is DateTime expiry ? AgentText.Date(DateOnly.FromDateTime(expiry.ToLocalTime().AddDays(-1))) : null,
        x.ExpiryDate <= DateTime.UtcNow);
}

// The Announcements page.
[McpServerToolType]
[Authorize(Roles = "Admin,CanPostAnnouncements")]
[RequiresFeature(CompanyFeature.Announcements)]
public class AnnouncementManagerTools(IAnnouncementService announcements, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_announcements_list", Title = "All announcements", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Every announcement at your location, including ones that have expired.")]
    public async Task<AnnouncementList> ListAsync([Description("For an Admin, every location's.")] bool allLocations = false) =>
        new([.. (await LoadAllAsync(allLocations)).Select(AnnouncementTools.Describe)]);

    [McpServerTool(Name = "lanyard_announcements_post", Title = "Post an announcement", Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Puts an announcement up for everyone at a location. With sendToStaff it's also emailed and pushed to all of them, so check the wording with the person first.")]
    public async Task<AnnouncementSaved> PostAsync(
        [Description("Up to 120 characters.")] string title,
        [Description("Plain text, up to 2000 characters.")] string body,
        [Description("Email and notify everyone at the location as well as showing it.")] bool sendToStaff,
        [Description("Keep it at the top.")] bool pinned = false,
        [Description("Last day it shows, yyyy-MM-dd. Leave out to show it until it's deleted.")] string? lastDay = null,
        [Description("Leave out for your current location.")] int? locationId = null,
        [Description("Also show it on kiosk screens nobody is signed in to, which customers can read. Off unless the person asks for it.")] bool showOnCustomerScreens = false) =>
        await SaveAsync(new Announcement
        {
            Title = title,
            Body = body,
            IsPinned = pinned,
            ShowOnCustomerScreens = showOnCustomerScreens,
            LocationId = await caller.ResolveLocationAsync(locationId),
            ExpiryDate = ReadLastDay(lastDay),
            CreatedByUserId = await caller.GetUserIdAsync()
        }, sendToStaff);

    [McpServerTool(Name = "lanyard_announcements_update", Title = "Change an announcement", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Changes an announcement. Only what you pass is changed. With sendToStaff it's also emailed and pushed to everyone at the location again.")]
    public async Task<AnnouncementSaved> UpdateAsync(
        Guid announcementId,
        string? title = null,
        string? body = null,
        bool? pinned = null,
        [Description("yyyy-MM-dd. An empty string removes it.")] string? lastDay = null,
        int? locationId = null,
        bool sendToStaff = false,
        [Description("Whether kiosk screens nobody is signed in to, which customers can read, show it.")] bool? showOnCustomerScreens = null)
    {
        Announcement existing = await LoadAsync(announcementId);

        return await SaveAsync(new Announcement
        {
            Id = existing.Id,
            Title = title ?? existing.Title,
            Body = body ?? existing.Body,
            IsPinned = pinned ?? existing.IsPinned,
            ShowOnCustomerScreens = showOnCustomerScreens ?? existing.ShowOnCustomerScreens,
            LocationId = locationId is int location ? await caller.ResolveLocationAsync(location) : existing.LocationId,
            ExpiryDate = lastDay is null ? existing.ExpiryDate : ReadLastDay(lastDay),
            IsActive = existing.IsActive,
            CreateDate = existing.CreateDate,
            CreatedByUserId = existing.CreatedByUserId
        }, sendToStaff);
    }

    [McpServerTool(Name = "lanyard_announcements_delete", Title = "Delete an announcement", Destructive = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Takes an announcement down for everyone.")]
    public async Task<AnnouncementDone> DeleteAsync(Guid announcementId)
    {
        Announcement announcement = await LoadAsync(announcementId);
        AgentCaller.Unwrap(await announcements.DeleteAnnouncementAsync(announcementId, await caller.GetScopeAsync()));

        return new AnnouncementDone($"Deleted {announcement.Title}.");
    }

    private async Task<List<Announcement>> LoadAllAsync(bool allLocations) =>
        AgentCaller.Unwrap(await announcements.GetAnnouncementsAsync(await caller.GetScopeAsync(), allLocations));

    private async Task<Announcement> LoadAsync(Guid id) =>
        (await LoadAllAsync(true)).FirstOrDefault(x => x.Id == id) ?? throw new McpException("There is no such announcement.");

    private async Task<AnnouncementSaved> SaveAsync(Announcement announcement, bool send)
    {
        LocationScope scope = await caller.GetScopeAsync();
        Guid id = AgentCaller.Unwrap(await announcements.SaveAnnouncementAsync(announcement, scope)).Id;
        string message = "Saved.";

        // Saved either way: a send that fails is reported, but the announcement is up.
        if (send)
        {
            Lanyard.Infrastructure.DTO.Result<int> sent = await announcements.SendAnnouncementAsync(id, scope, await caller.GetUserIdAsync());
            message = !sent.IsSuccess ? $"Saved, but it couldn't be sent: {sent.Error}"
                : sent.Data == 0 ? "Saved. There's nobody else at that location to send it to."
                : $"Saved and sent to {sent.Data} {(sent.Data == 1 ? "person" : "people")}.";
        }

        return new AnnouncementSaved(AnnouncementTools.Describe(await LoadAsync(id)), message);
    }

    // Stored as the end of that day in the server's time zone, as the dialog stores it.
    private static DateTime? ReadLastDay(string? lastDay) =>
        string.IsNullOrWhiteSpace(lastDay) ? null : AgentCaller.ParseDate(lastDay, nameof(lastDay)).AddDays(1).ToDateTime(TimeOnly.MinValue).ToUniversalTime();
}
