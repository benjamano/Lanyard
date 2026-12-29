using Lanyard.Infrastructure.Enum;

namespace Lanyard.Application.Services.Notifications;

public enum NotificationTopicGroup
{
    Shifts,
    Cover,
    TimeOff,
    Chat,
    Announcements,
    Kiosks,
    Operations
}

// How one topic is described in Notification settings, and what someone gets before they have
// chosen anything. ManagerOnly topics are only ever sent to Managers/Admins, so the settings card
// hides them from everyone else.
public record NotificationTopicInfo(
    NotificationTopic Topic,
    NotificationTopicGroup Group,
    string Label,
    string Description,
    bool DefaultPush,
    bool DefaultEmail,
    bool ManagerOnly,
    bool PushAvailable = true,
    bool EmailAvailable = true);

// The effective choice for one topic: the person's saved row, or the default.
public record TopicPreference(NotificationTopic Topic, bool Push, bool Email);

public static class NotificationTopics
{
    // Email stays on by default for every topic that emailed before push existed, so nobody loses
    // those. Open shifts, swaps and requests to review are frequent and only matter for a few
    // hours, so they are push-only unless someone opts in to email. Push is on by default but
    // only reaches devices where someone switched it on.
    public static readonly IReadOnlyList<NotificationTopicInfo> All =
    [
        new(NotificationTopic.RotaChanged, NotificationTopicGroup.Shifts,
            "Rota changes", "Your shifts are published, moved or removed.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),
        new(NotificationTopic.ShiftReminder, NotificationTopicGroup.Shifts,
            "Shift reminders", "A reminder before each shift you're working.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),
        new(NotificationTopic.OpenShift, NotificationTopicGroup.Cover,
            "Open shifts", "A shift you could work is open.", DefaultPush: true, DefaultEmail: false, ManagerOnly: false),
        new(NotificationTopic.SwapRequest, NotificationTopicGroup.Cover,
            "Swaps", "A colleague is looking for a swap, or has offered you one.", DefaultPush: true, DefaultEmail: false, ManagerOnly: false),
        new(NotificationTopic.ShiftClaimDecided, NotificationTopicGroup.Cover,
            "Pick-up, call-off and swap decisions", "Whether you got a shift, were let off one, or your swap went ahead.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),
        new(NotificationTopic.ShiftClaimPending, NotificationTopicGroup.Cover,
            "Shift requests to review", "Someone at your location wants to pick up, call off or swap a shift.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),
        new(NotificationTopic.TimeOffDecided, NotificationTopicGroup.TimeOff,
            "Time off decisions", "Your time off is approved, rejected or changed by a manager.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),
        new(NotificationTopic.TimeOffRequested, NotificationTopicGroup.TimeOff,
            "Time off requests", "Someone at your location asks for time off.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),

        // Chat messages come by push as they arrive; the email is one daily summary instead of one
        // per message, so each is a single-channel topic.
        new(NotificationTopic.DirectMessage, NotificationTopicGroup.Chat,
            "Direct messages", "Someone sends you a message.", DefaultPush: true, DefaultEmail: false, ManagerOnly: false, EmailAvailable: false),
        new(NotificationTopic.GroupMessage, NotificationTopicGroup.Chat,
            "Group messages", "A new message in one of your groups.", DefaultPush: true, DefaultEmail: false, ManagerOnly: false, EmailAvailable: false),
        new(NotificationTopic.ChannelMessage, NotificationTopicGroup.Chat,
            "Channel messages", "A new message in your location or company channel.", DefaultPush: false, DefaultEmail: false, ManagerOnly: false, EmailAvailable: false),
        new(NotificationTopic.PinnedPost, NotificationTopicGroup.Chat,
            "Pinned posts", "Your managers pin a post in one of your channels.", DefaultPush: true, DefaultEmail: false, ManagerOnly: false),
        new(NotificationTopic.ChatUnreadEmail, NotificationTopicGroup.Chat,
            "Unread messages email", "A daily email when messages have been waiting for you for a day.", DefaultPush: false, DefaultEmail: true, ManagerOnly: false, PushAvailable: false),
        new(NotificationTopic.ChatReportReviewed, NotificationTopicGroup.Chat,
            "Your reports", "A manager has reviewed a message you reported.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),
        new(NotificationTopic.ChatReport, NotificationTopicGroup.Chat,
            "Reported messages", "Someone at your location reports a chat message.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),

        // Only sent when the manager posting it ticks "Email and notify staff", so it is rare and
        // meant to be read: on by both channels.
        new(NotificationTopic.Announcement, NotificationTopicGroup.Announcements,
            "Announcements", "Your managers send out an announcement for your location.", DefaultPush: true, DefaultEmail: true, ManagerOnly: false),

        // Sent by KioskAlertMonitorHostedService during the location's opening hours. A kiosk
        // being down is worth an email; one that needs attention is not urgent, so push only.
        new(NotificationTopic.KioskOffline, NotificationTopicGroup.Kiosks,
            "Kiosk offline", "A kiosk at your location stops responding, and when it's back.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),
        new(NotificationTopic.KioskNeedsAttention, NotificationTopicGroup.Kiosks,
            "Kiosk needs attention", "A kiosk has had a problem for 10 minutes, such as low disk space or its lighting not connected.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // Found overnight, so there is time to fix it before opening: push only.
        new(NotificationTopic.KioskSelfTestFailed, NotificationTopicGroup.Kiosks,
            "Kiosk failed its nightly self-test", "A kiosk at your location finds a problem when it tests itself at night.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // Raised on the Operations alerts page by OperationsAlertWriter, once per failing rule until
        // it runs cleanly again, so a rule that fails every minute doesn't send one every minute.
        new(NotificationTopic.AutomationRuleFailed, NotificationTopicGroup.Operations,
            "Automation rule failed", "An automation rule ran but one of its actions failed.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // Missed clock-ins matter within minutes, so push only. Training and documents come as one
        // summary per sweep (ComplianceAlertSweepHostedService) and are worth an email.
        new(NotificationTopic.MissedClockIn, NotificationTopicGroup.Operations,
            "Missed clock-in", "Someone at your location hasn't clocked in for a shift that has started.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),
        new(NotificationTopic.TrainingOverdue, NotificationTopicGroup.Operations,
            "Training overdue", "Someone at your location has training past its due date.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),
        new(NotificationTopic.StaffDocumentExpiring, NotificationTopicGroup.Operations,
            "Staff documents expiring", "A staff document at your location is due for renewal or has expired.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),

        // Raised once per failing location until an import runs cleanly again, so a login that keeps
        // failing doesn't notify every five minutes. Worth an email: bookings stop syncing until fixed.
        new(NotificationTopic.PartyBookingImportFailed, NotificationTopicGroup.Operations,
            "Booking import failed", "The automatic party booking import for one of your locations couldn't run.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true),

        // Once per checklist per day, when it goes past its due time with tasks left. Push only:
        // it matters on the day, and the Checklists Today page has the history.
        new(NotificationTopic.ChecklistMissed, NotificationTopicGroup.Operations,
            "Checklist missed", "An opening, closing or other checklist at your location wasn't finished in time.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // The moment someone records a reading outside its task's range, for tasks set to notify.
        // Push only: someone has to act on it now (move the stock, call the engineer).
        new(NotificationTopic.ChecklistReadingOutOfRange, NotificationTopicGroup.Operations,
            "Checklist reading out of range", "A fridge temperature or other checklist reading at your location was outside its acceptable range.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // One summary per location each time parties change (a booking saved, or an import run), never
        // one per day, so a season of imported bookings is a single push. Push only: it's about the
        // coming fortnight's rota, and the alert stays on the Alerts page until it's sorted.
        new(NotificationTopic.PartyStaffingOutOfDate, NotificationTopicGroup.Operations,
            "Party staffing out of date", "A party was booked, moved or cancelled after the rota for its day was built.", DefaultPush: true, DefaultEmail: false, ManagerOnly: true),

        // Rare and time-bound (the stores and GDPR expect an answer), so push and email. Admins only:
        // the alert is company-wide, and only an Admin can approve or decline.
        new(NotificationTopic.AccountDeletionRequested, NotificationTopicGroup.Operations,
            "Account deletion requests", "Someone in your company asked for their account to be deleted.", DefaultPush: true, DefaultEmail: true, ManagerOnly: true)
    ];

    public static NotificationTopicInfo Get(NotificationTopic topic) =>
        All.FirstOrDefault(x => x.Topic == topic)
        ?? throw new ArgumentOutOfRangeException(nameof(topic), topic, "Every topic needs an entry in NotificationTopics.All.");

    public static TopicPreference Default(NotificationTopic topic)
    {
        NotificationTopicInfo info = Get(topic);

        return new TopicPreference(topic, info.DefaultPush, info.DefaultEmail);
    }

    public static string GroupLabel(NotificationTopicGroup group) => group switch
    {
        NotificationTopicGroup.Shifts => "Shifts",
        NotificationTopicGroup.Cover => "Cover and swaps",
        NotificationTopicGroup.TimeOff => "Time off",
        NotificationTopicGroup.Chat => "Chat",
        NotificationTopicGroup.Announcements => "Announcements",
        NotificationTopicGroup.Kiosks => "Kiosks",
        NotificationTopicGroup.Operations => "Operations alerts",
        _ => group.ToString()
    };
}
