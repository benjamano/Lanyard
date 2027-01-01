using Lanyard.Infrastructure.DTO.Notifications;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lib.Net.Http.WebPush;

namespace Lanyard.Application.Services.Notifications;

// One push notification as the service worker shows it. Tag groups notifications on the phone:
// a newer one with the same tag replaces the older one instead of stacking up. Chat is set for
// chat messages only: the service worker uses it to show the conversation as a thread.
public record PushContent(string Title, string Body, string Url, string Tag, PushMessageUrgency Urgency, TimeSpan TimeToLive,
    ChatPushLine? Chat = null)
{
    // Off for an alert that is tried again and again while something is wrong, so that a long
    // outage can't use up the five failures after which WebPushSender forgets a device.
    public bool FailuresCountAgainstDevice { get; init; } = true;
}

// One chat message as the service worker adds it to the conversation's notification. Conversation
// is null for a direct message. Text is empty for anyone who has turned message text off.
public record ChatPushLine(string Sender, string Text, string? Conversation);

// The push wording for each notification payload. Kept short enough for a lock screen, and in
// the same words as the matching email subject so the two read as one message.
public static class PushContentBuilder
{
    public static PushContent Build(NotificationPayload payload, DateOnly today) => payload switch
    {
        RotaChangedPayload rota => Rota(rota),
        ShiftReminderPayload reminder => Reminder(reminder, today),
        TimeOffRequestedPayload requested => new PushContent(
            $"{requested.RequesterName} has asked for time off",
            $"{requested.TypeName} · {TimeOffFormat.DateRange(requested.Start, requested.End)} · {requested.Amount}",
            "/manage/rota/time-off",
            // One per request: separate requests must not replace each other on the manager's phone.
            $"time-off-request-{requested.LocationId}-{requested.Start:yyyyMMdd}-{requested.End:yyyyMMdd}-{requested.RequesterName}",
            PushMessageUrgency.Normal,
            TimeSpan.FromDays(3)),
        TimeOffDecidedPayload decided => Decided(decided),
        _ when ShiftClaimNotices.Handles(payload) => FromNotice(payload),
        ChatMessagePayload chat => ChatMessage(chat),
        PinnedPostPayload pinned => new PushContent($"📌 {pinned.ChannelName}",
            string.IsNullOrWhiteSpace(pinned.Preview) ? $"{pinned.AuthorName} pinned a post" : $"{pinned.AuthorName}: {pinned.Preview}",
            $"/chat/{pinned.ConversationId}", $"pinned-{pinned.ConversationId:N}", PushMessageUrgency.Normal, TimeSpan.FromDays(3)),
        _ when ChatNotices.Handles(payload) => FromChatNotice(payload),
        AnnouncementPayload announcement => Announcement(announcement),
        _ when KioskNotices.Handles(payload) => FromKioskNotice(payload),
        OperationsAlertPayload alert => FromOperationsAlert(alert),
        _ => throw new ArgumentOutOfRangeException(nameof(payload), payload.GetType().Name, "No push wording for this payload.")
    };

    private static PushContent Rota(RotaChangedPayload rota)
    {
        bool onlyNew = rota.Changed.Count == 0 && rota.Removed.Count == 0;
        string title = onlyNew ? $"New shifts at {rota.LocationName}" : $"Your rota at {rota.LocationName} has changed";

        List<string> parts = [];

        if (rota.Added.Count > 0)
        {
            parts.Add(Count(rota.Added.Count, "new shift", "new shifts"));
        }

        if (rota.Changed.Count > 0)
        {
            parts.Add(Count(rota.Changed.Count, "changed", "changed"));
        }

        if (rota.Removed.Count > 0)
        {
            parts.Add(Count(rota.Removed.Count, "removed", "removed"));
        }

        // With one shift involved, name it; otherwise the counts say more than a list would.
        List<ShiftEmailLine> all = [.. rota.Added, .. rota.Changed, .. rota.Removed];
        string kind = rota.Added.Count == 1 ? "new" : rota.Changed.Count == 1 ? "changed" : "removed";
        string body = all.Count == 1 ? $"{ShiftClaimNotices.Line(all[0])} ({kind})" : string.Join(", ", parts);

        return new PushContent(title, body, "/rota", $"rota-{rota.LocationId}", PushMessageUrgency.Normal, TimeSpan.FromDays(3));
    }

    private static PushContent Reminder(ShiftReminderPayload reminder, DateOnly today)
    {
        string day = reminder.Shift.Date == today ? "today"
            : reminder.Shift.Date == today.AddDays(1) ? "tomorrow"
            : reminder.Shift.Date.ToString("ddd d MMM", RotaFormat.Uk);

        string body = reminder.Shift.PositionName is { Length: > 0 } position
            ? $"{reminder.Shift.TimeRange} at {reminder.LocationName} · {position}"
            : $"{reminder.Shift.TimeRange} at {reminder.LocationName}";

        // A reminder delivered after the shift has started is noise, so it expires within the day.
        return new PushContent($"You're working {day}", body, "/rota", $"shift-reminder-{reminder.Shift.Date:yyyyMMdd}",
            PushMessageUrgency.High, TimeSpan.FromHours(12));
    }

    private static PushContent Decided(TimeOffDecidedPayload decided)
    {
        string title = decided.Outcome switch
        {
            TimeOffEmailOutcome.Approved => "Your time off is approved",
            TimeOffEmailOutcome.Rejected => "Your time off wasn't approved",
            TimeOffEmailOutcome.Withdrawn => "Your approved time off has been withdrawn",
            TimeOffEmailOutcome.CutShort => "Your time off has been cut short",
            _ => "Time off has been recorded for you"
        };

        string body = $"{decided.TypeName} · {TimeOffFormat.DateRange(decided.Start, decided.End)}";

        if (!string.IsNullOrWhiteSpace(decided.Reason))
        {
            body += $" · \"{decided.Reason}\"";
        }

        return new PushContent(title, body, "/rota/time-off", $"time-off-{decided.Start:yyyyMMdd}", PushMessageUrgency.Normal, TimeSpan.FromDays(3));
    }

    // Open shifts and pick-ups are time-sensitive: someone has called off and the gap needs filling.
    private static PushContent FromNotice(NotificationPayload payload)
    {
        Notice notice = ShiftClaimNotices.For(payload);
        bool urgent = payload is OpenShiftPayload or ShiftClaimPendingPayload or ShiftClaimDecidedPayload;

        return new PushContent(notice.Title, string.Join(" · ", notice.Lines), notice.Url, notice.Tag,
            urgent ? PushMessageUrgency.High : PushMessageUrgency.Normal, TimeSpan.FromDays(2));
    }

    // "Tom Hughes" / "Tom Hughes in Weekend crew", with the message (or just that there is one,
    // for anyone who has turned message text off - Preview is empty then). Same tag per
    // conversation, so a burst of messages shows as one notification: the service worker stacks
    // them into a thread from Chat, and falls back to Title/Body if it can't.
    private static PushContent ChatMessage(ChatMessagePayload chat)
    {
        string title = chat.IsGroup ? $"{chat.AuthorName} in {chat.ConversationName}" : chat.AuthorName;
        string body = string.IsNullOrWhiteSpace(chat.Preview) ? "New message" : chat.Preview;

        return new PushContent(title, body, $"/chat/{chat.ConversationId}", $"chat-{chat.ConversationId:N}", PushMessageUrgency.High, TimeSpan.FromDays(1),
            new ChatPushLine(chat.AuthorName, chat.Preview.Trim(), chat.IsGroup ? chat.ConversationName : null));
    }

    private static PushContent FromChatNotice(NotificationPayload payload)
    {
        Notice notice = ChatNotices.For(payload);

        return new PushContent(notice.Title, string.Join(" · ", notice.Lines), notice.Url, notice.Tag, PushMessageUrgency.Normal, TimeSpan.FromDays(2));
    }

    // Offline is urgent so it wakes a phone in power saving; the rest can wait. A day's TTL: an
    // alert that arrives later than that is out of date.
    private static PushContent FromKioskNotice(NotificationPayload payload)
    {
        Notice notice = KioskNotices.For(payload);
        PushMessageUrgency urgency = payload is KioskOfflinePayload ? PushMessageUrgency.High : PushMessageUrgency.Normal;

        return new PushContent(notice.Title, string.Join(" · ", notice.Lines), notice.Url, notice.Tag, urgency, TimeSpan.FromDays(1));
    }

    private static PushContent FromOperationsAlert(OperationsAlertPayload alert)
    {
        Notice notice = OperationsAlertNotices.For(alert);
        PushMessageUrgency urgency = alert.Severity == OperationsAlertSeverity.Critical ? PushMessageUrgency.High : PushMessageUrgency.Normal;

        // The last line ("Open Operations alerts...") is for the email button; a tap does that.
        return new PushContent(notice.Title, string.Join(" · ", notice.Lines.Take(notice.Lines.Count - 1)), notice.Url, notice.Tag, urgency, TimeSpan.FromDays(1));
    }

    // The body is cut to lock-screen length; the tap opens the home page, where the
    // Announcements widget shows it in full.
    private static PushContent Announcement(AnnouncementPayload announcement)
    {
        Notice notice = AnnouncementNotices.For(announcement);
        string body = announcement.Body.ReplaceLineEndings(" ").Trim();

        if (body.Length > AnnouncementNotices.PushBodyLength)
        {
            body = $"{body[..AnnouncementNotices.PushBodyLength].TrimEnd()}…";
        }

        return new PushContent($"📣 {announcement.Title}", body, notice.Url, notice.Tag, PushMessageUrgency.Normal, TimeSpan.FromDays(3));
    }

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";
}
