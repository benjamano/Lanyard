using System.ComponentModel;
using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Notifications;
using Lanyard.Infrastructure.Enum;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Lanyard.Mcp.Tools;

public record NotificationSetting(
    string Topic, string Group, string Name, string What,
    [property: Description("Null when this one can't be sent that way.")] bool? Push,
    [property: Description("Null when this one can't be sent that way.")] bool? Email);

public record NotificationDevice(Guid Id, string Device, string Added, string LastSeen, string? LastNotified);

public record NotificationSettings(List<NotificationSetting> Topics, bool ChatPreviews, List<NotificationDevice> Devices);

public record StaffDevices(string Name, int WithAppInstalled, int GettingNotifications);

public record NotificationDone(string Message);

// Notification settings on the Account page. Always the person's own.
[McpServerToolType]
[Authorize]
public class NotificationTools(INotificationPreferenceService preferences, IPushSubscriptionService devices, AgentCaller caller)
{
    [McpServerTool(Name = "lanyard_notifications_settings", Title = "Your notification settings", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("What Lanyard notifies and emails you about, and the devices that get your notifications.")]
    public async Task<NotificationSettings> SettingsAsync()
    {
        string userId = await caller.GetUserIdAsync();
        Dictionary<NotificationTopic, TopicPreference> chosen = AgentCaller.Unwrap(await preferences.GetForUserAsync(userId)).ToDictionary(x => x.Topic);

        return new NotificationSettings(
            [.. (await GetTopicsAsync()).Select(x => Describe(x, chosen.GetValueOrDefault(x.Topic) ?? NotificationTopics.Default(x.Topic)))],
            AgentCaller.Unwrap(await preferences.GetShowMessagePreviewsAsync(userId)),
            [.. AgentCaller.Unwrap(await devices.GetForUserAsync(userId)).Select(x => new NotificationDevice(
                x.Id, x.DeviceLabel, AgentText.Date(x.CreatedUtc), AgentText.Date(x.LastSeenUtc), AgentText.DateAndTime(x.LastSuccessUtc)))]);
    }

    [McpServerTool(Name = "lanyard_notifications_set_topic", Title = "Choose what you're notified about", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Turns push notifications or emails on or off for one topic, for you only. Push still needs switching on at each phone or computer.")]
    public async Task<NotificationSetting> SetTopicAsync([Description("A topic from lanyard_notifications_settings.")] string topic, bool? push = null, bool? email = null)
    {
        NotificationTopic wanted = AgentCaller.ParseEnum<NotificationTopic>(topic, nameof(topic));
        NotificationTopicInfo info = (await GetTopicsAsync()).FirstOrDefault(x => x.Topic == wanted) ?? throw new McpException("That isn't one of your topics.");

        if (push is null && email is null)
        {
            throw new McpException("Say whether push or email should be on or off.");
        }

        if ((push is not null && !info.PushAvailable) || (email is not null && !info.EmailAvailable))
        {
            throw new McpException($"{info.Label} can't be sent by {(push is not null && !info.PushAvailable ? "push" : "email")}.");
        }

        string userId = await caller.GetUserIdAsync();
        TopicPreference now = AgentCaller.Unwrap(await preferences.GetForUserAsync(userId)).FirstOrDefault(x => x.Topic == wanted) ?? NotificationTopics.Default(wanted);

        return Describe(info, AgentCaller.Unwrap(await preferences.SaveAsync(userId, wanted, push ?? now.Push, email ?? now.Email)));
    }

    [McpServerTool(Name = "lanyard_notifications_set_chat_previews", Title = "Show messages in notifications", Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Whether your chat notifications show what the message says.")]
    public async Task<NotificationDone> SetPreviewsAsync(bool show)
    {
        AgentCaller.Unwrap(await preferences.SetShowMessagePreviewsAsync(await caller.GetUserIdAsync(), show));

        return new NotificationDone(show ? "Notifications show the message." : "Notifications don't show the message.");
    }

    [McpServerTool(Name = "lanyard_notifications_remove_device", Title = "Stop notifications on a device", Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Stops your notifications on one of your devices. They can only be switched back on from that device.")]
    public async Task<NotificationDone> RemoveDeviceAsync([Description("From lanyard_notifications_settings.")] Guid deviceId)
    {
        string userId = await caller.GetUserIdAsync();

        if (AgentCaller.Unwrap(await devices.GetForUserAsync(userId)).All(x => x.Id != deviceId))
        {
            throw new McpException("That isn't one of your devices.");
        }

        AgentCaller.Unwrap(await devices.RemoveByIdAsync(userId, deviceId));

        return new NotificationDone("That device won't get your notifications any more.");
    }

    // The settings card leaves manager topics out for everyone else.
    private async Task<IEnumerable<NotificationTopicInfo>> GetTopicsAsync()
    {
        LocationScope scope = await caller.GetScopeAsync();

        return NotificationTopics.All.Where(x => !x.ManagerOnly || scope.IsAdmin || scope.IsManager);
    }

    private static NotificationSetting Describe(NotificationTopicInfo info, TopicPreference chosen) => new(
        info.Topic.ToString(), NotificationTopics.GroupLabel(info.Group), info.Label, info.Description,
        info.PushAvailable ? chosen.Push : null, info.EmailAvailable ? chosen.Email : null);
}

// The line on a staff member's page saying whether notifications can reach them.
[McpServerToolType]
[Authorize(Roles = "Admin,Manager")]
public class StaffDeviceTools(IAppInstallationService installations, AgentCaller caller, AgentLookups lookups)
{
    [McpServerTool(Name = "lanyard_notifications_staff_devices", Title = "Can someone be notified", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("How many of someone's devices have Lanyard installed, and how many get notifications.")]
    public async Task<StaffDevices> ForStaffAsync(string userId)
    {
        Dictionary<string, string> people = (await caller.GetScopeAsync()).IsAdmin
            ? await lookups.GetNamesAsync()
            : (await lookups.GetPeopleHereAsync()).ToDictionary(x => x.Id, x => x.GetName());

        string name = people.GetValueOrDefault(userId) ?? throw new McpException("There is nobody you can see with that user id.");
        DeviceReachSummary found = AgentCaller.Unwrap(await installations.GetSummaryAsync(userId));

        return new StaffDevices(name, found.InstalledDevices, found.PushDevices);
    }
}
