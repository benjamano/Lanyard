using Lanyard.Application.Services.Locations;
using Lanyard.Application.Services.Notifications;
using Lanyard.Application.Services.Scheduling;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Chat;
using Lanyard.Infrastructure.DTO.Notifications;
using Lanyard.Infrastructure.DTO.Scheduling;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lanyard.Application.Services.Chat;

public class ChatModerationService(
    IDbContextFactory<ApplicationDbContext> factory,
    INotificationDispatcher notifications,
    IChatEventBus eventBus,
    TimeProvider timeProvider,
    ILogger<ChatModerationService> logger) : IChatModerationService
{
    public const int MaxDetailsLength = 1000;

    private readonly IDbContextFactory<ApplicationDbContext> _factory = factory;
    private readonly INotificationDispatcher _notifications = notifications;
    private readonly IChatEventBus _eventBus = eventBus;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<ChatModerationService> _logger = logger;

    private DateTime Now => _timeProvider.GetUtcNow().UtcDateTime;

    public async Task<Result<ChatReport>> ReportAsync(string reporterUserId, Guid messageId, ChatReportReason reason, string? details, bool alsoBlock)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ChatMessage? message = await ctx.ChatMessages
                .AsNoTracking()
                .TagWith("Reported chat message with its conversation, to check it can be reported")
                .TagWithCallSite()
                .Include(x => x.Conversation)
                .FirstOrDefaultAsync(x => x.Id == messageId);

            // Only someone in the conversation can report from it: the same answer for a message
            // that doesn't exist, so a guessed id reveals nothing.
            bool isMember = message is not null && await ctx.ChatMembers.AsNoTracking()
                .TagWith("Whether the reporter is a member of the conversation at the time the message was sent")
                .TagWithCallSite()
                .AnyAsync(x => x.ConversationId == message.ConversationId && x.UserId == reporterUserId && x.LeftUtc == null
                    && x.JoinedUtc <= message.CreateUtc);

            if (message is null || !isMember)
            {
                return Result<ChatReport>.Fail("That message isn't available.");
            }

            if (message.AuthorUserId == reporterUserId)
            {
                return Result<ChatReport>.Fail("You can't report your own message. Delete it instead.");
            }

            if (message.IsDeleted)
            {
                return Result<ChatReport>.Fail("That message has already been removed.");
            }

            if (await ctx.ChatReports
                .TagWith("Whether the reporter already has an open report on this message")
                .TagWithCallSite()
                .AnyAsync(x => x.MessageId == messageId && x.ReporterUserId == reporterUserId && x.Status == ChatReportStatus.Open))
            {
                return Result<ChatReport>.Fail("You've already reported this message. A manager will look at it.");
            }

            // Reviewed by the managers of the reporter's own location in this company.
            int? locationId = await ctx.UserLocationMemberships
                .AsNoTracking()
                .TagWith("Location the reporter belongs to in the message's company, to route the report")
                .TagWithCallSite()
                .Where(x => x.UserId == reporterUserId && x.Location!.CompanyId == message.Conversation!.CompanyId && x.Location.IsActive)
                .OrderBy(x => x.LocationId)
                .Select(x => (int?)x.LocationId)
                .FirstOrDefaultAsync();

            if (locationId is null)
            {
                return Result<ChatReport>.Fail("You need to belong to a location to report a message.");
            }

            DateTime now = Now;

            ChatReport report = new()
            {
                Id = Guid.NewGuid(),
                MessageId = messageId,
                ReporterUserId = reporterUserId,
                ReportedUserId = message.AuthorUserId,
                Reason = reason,
                Details = string.IsNullOrWhiteSpace(details) ? null : details.Trim()[..Math.Min(details.Trim().Length, MaxDetailsLength)],
                MessageHtmlSnapshot = message.BodyHtml,
                MessageSentUtc = message.CreateUtc,
                LocationId = locationId.Value,
                CreatedUtc = now
            };

            ctx.ChatReports.Add(report);

            bool blocked = false;

            if (alsoBlock && message.Conversation!.Kind == ChatConversationKind.Direct
                && !await ctx.ChatBlocks
                    .TagWith("Whether the reporter has already blocked the message author")
                    .TagWithCallSite()
                    .AnyAsync(x => x.BlockerUserId == reporterUserId && x.BlockedUserId == message.AuthorUserId))
            {
                ctx.ChatBlocks.Add(new ChatBlock { Id = Guid.NewGuid(), BlockerUserId = reporterUserId, BlockedUserId = message.AuthorUserId, CreatedUtc = now });
                blocked = true;
            }

            await ctx.SaveChangesAsync();

            _logger.LogInformation("{ReporterId} reported chat message {MessageId} ({Reason}); location {LocationId}", reporterUserId, messageId, reason, locationId);

            try
            {
                List<string> managers = await SchedulingRecipients.ManagersOfLocationAsync(ctx, locationId.Value);
                _notifications.Enqueue(managers.Where(x => x != message.AuthorUserId && x != reporterUserId), NotificationTopic.ChatReport, new ChatReportedPayload(locationId.Value));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Saved chat report {ReportId} but couldn't notify managers", report.Id);
            }

            // Only a block changes what anyone sees; an empty recipient list would mean "everyone".
            if (blocked)
            {
                _eventBus.Publish(new ChatEvent(message.ConversationId, [reporterUserId, message.AuthorUserId], ChatEventKind.ConversationChanged));
            }

            return Result<ChatReport>.Ok(report);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report chat message {MessageId}", messageId);
            return Result<ChatReport>.Fail($"Couldn't send the report: {ex.Message}");
        }
    }

    public async Task<Result<List<ChatReportView>>> GetReportsAsync(LocationScope scope, int locationId, bool openOnly, string? viewerUserId)
    {
        try
        {
            if (!SchedulingAccess.CanManageLocation(scope, locationId))
            {
                return Result<List<ChatReportView>>.Fail("You can only review reports for your own location.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IQueryable<ChatReport> query = ctx.ChatReports
                .AsNoTracking()
                .TagWith("Chat reports for a location with reporter, reported user and message, for review")
                .TagWithCallSite()
                .Include(x => x.Reporter)
                .Include(x => x.Reported)
                .Include(x => x.Message).ThenInclude(x => x!.Conversation)
                .Where(x => x.LocationId == locationId);

            if (!scope.IsAdmin && viewerUserId is not null)
            {
                query = query.Where(x => x.ReportedUserId != viewerUserId);
            }

            query = openOnly
                ? query.Where(x => x.Status == ChatReportStatus.Open)
                : query.Where(x => x.CreatedUtc > Now.AddDays(-90));

            List<ChatReport> reports = await query
                .OrderBy(x => x.Status)
                .ThenByDescending(x => x.CreatedUtc)
                .ToListAsync();

            // Only the snapshot and who's involved leave this method - never the message's
            // conversation, its other messages or its members.
            List<ChatReportView> views = reports
                .Select(x =>
                {
                    ChatConversationKind? kind = x.Message?.Conversation?.Kind;
                    bool wasDirect = kind == ChatConversationKind.Direct;
                    bool stillVisible = x.Message is { IsDeleted: false };
                    string where = kind switch
                    {
                        ChatConversationKind.Direct => "direct message",
                        ChatConversationKind.LocationChannel or ChatConversationKind.CompanyChannel => $"in {x.Message!.Conversation!.Name}",
                        _ => "group message"
                    };

                    return new ChatReportView(StripConversation(x), RotaNames.For(x.Reporter), RotaNames.For(x.Reported), wasDirect, stillVisible) { WhereLabel = where };
                })
                .ToList();

            return Result<List<ChatReportView>>.Ok(views);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load chat reports for location {LocationId}", locationId);
            return Result<List<ChatReportView>>.Fail($"Failed to load reports: {ex.Message}");
        }
    }

    public async Task<Result<bool>> ResolveAsync(LocationScope scope, Guid reportId, bool removeMessage, bool suspend, int? suspendDays, string? outcome, string reviewerUserId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ChatReport? report = await ctx.ChatReports
                .TagWith("Chat report being resolved, with its message and location")
                .TagWithCallSite()
                .Include(x => x.Message)
                .Include(x => x.Location)
                .FirstOrDefaultAsync(x => x.Id == reportId);

            if (report is null || !SchedulingAccess.CanManageLocation(scope, report.LocationId))
            {
                return Result<bool>.Fail("That report isn't available.");
            }

            if (report.Status != ChatReportStatus.Open)
            {
                return Result<bool>.Fail("That report has already been dealt with.");
            }

            if (!scope.IsAdmin && report.ReportedUserId == reviewerUserId)
            {
                return Result<bool>.Fail("This report is about you, so another manager needs to review it.");
            }

            if (suspend && suspendDays is <= 0 or > 365)
            {
                return Result<bool>.Fail("Choose how long to suspend them for.");
            }

            DateTime now = Now;
            int companyId = report.Location!.CompanyId;

            if (removeMessage && report.Message is { IsDeleted: false } message)
            {
                ChatRules.Erase(message, reviewerUserId, now);
            }

            if (suspend)
            {
                ctx.ChatSuspensions.Add(new ChatSuspension
                {
                    Id = Guid.NewGuid(),
                    UserId = report.ReportedUserId,
                    CompanyId = companyId,
                    CreatedUtc = now,
                    UntilUtc = suspendDays is int days ? now.AddDays(days) : null,
                    Reason = string.IsNullOrWhiteSpace(outcome) ? $"Reported message ({report.Reason})" : outcome.Trim(),
                    ImposedByUserId = reviewerUserId
                });
            }

            report.Status = removeMessage || suspend ? ChatReportStatus.ActionTaken : ChatReportStatus.Dismissed;
            report.ReviewedByUserId = reviewerUserId;
            report.ReviewedUtc = now;
            report.Outcome = string.IsNullOrWhiteSpace(outcome) ? null : outcome.Trim();

            // Anyone else who reported the same message has had it dealt with too.
            List<ChatReport> sameMessage = await ctx.ChatReports
                .TagWith("Other open reports on the same message, resolved together")
                .TagWithCallSite()
                .Where(x => x.MessageId == report.MessageId && x.Id != report.Id && x.Status == ChatReportStatus.Open && x.LocationId == report.LocationId)
                .ToListAsync();

            foreach (ChatReport other in sameMessage)
            {
                other.Status = report.Status;
                other.ReviewedByUserId = reviewerUserId;
                other.ReviewedUtc = now;
                other.Outcome = report.Outcome;
            }

            await ctx.SaveChangesAsync();

            _logger.LogInformation("{ReviewerId} resolved chat report {ReportId}: remove={Remove} suspend={Suspend} days={Days}",
                reviewerUserId, reportId, removeMessage, suspend, suspendDays);

            // The reporters learn it's been dealt with, not what was done; the reported person
            // isn't told who reported them.
            _notifications.Enqueue([report.ReporterUserId, .. sameMessage.Select(x => x.ReporterUserId)], NotificationTopic.ChatReportReviewed,
                new ChatReportReviewedPayload(report.LocationId));

            if (removeMessage && report.Message is not null)
            {
                List<string> members = await ctx.ChatMembers.AsNoTracking().TagWith("Active members of the channel, to tell them the message was removed").TagWithCallSite()
                    .Where(x => x.ConversationId == report.Message.ConversationId && x.LeftUtc == null)
                    .Select(x => x.UserId)
                    .ToListAsync();

                _eventBus.Publish(new ChatEvent(report.Message.ConversationId, members, ChatEventKind.MessageChanged));
            }

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve chat report {ReportId}", reportId);
            return Result<bool>.Fail($"Couldn't save the decision: {ex.Message}");
        }
    }

    public async Task<Result<List<ChatSuspensionView>>> GetSuspensionsAsync(LocationScope scope, int companyId)
    {
        try
        {
            if (!SchedulingAccess.CanManageCompany(scope, companyId))
            {
                return Result<List<ChatSuspensionView>>.Fail("You can only see suspensions at your own company.");
            }

            DateTime now = Now;
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<ChatSuspension> suspensions = await ctx.ChatSuspensions
                .AsNoTracking()
                .TagWith("Active chat suspensions in the company with the suspended user")
                .TagWithCallSite()
                .Include(x => x.User)
                .Where(x => x.CompanyId == companyId && x.LiftedUtc == null && (x.UntilUtc == null || x.UntilUtc > now))
                .OrderBy(x => x.CreatedUtc)
                .ToListAsync();

            List<string> imposers = suspensions.Select(x => x.ImposedByUserId).Distinct().ToList();
            Dictionary<string, string> names = await ctx.Users.AsNoTracking().TagWith("Names of the managers who imposed the suspensions").TagWithCallSite()
                .Where(x => imposers.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => RotaNames.For(x));

            return Result<List<ChatSuspensionView>>.Ok(suspensions
                .Select(x => new ChatSuspensionView(x, RotaNames.For(x.User), names.GetValueOrDefault(x.ImposedByUserId, "A manager")))
                .ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load chat suspensions for company {CompanyId}", companyId);
            return Result<List<ChatSuspensionView>>.Fail($"Failed to load suspensions: {ex.Message}");
        }
    }

    public async Task<Result<bool>> LiftSuspensionAsync(LocationScope scope, Guid suspensionId, string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ChatSuspension? suspension = await ctx.ChatSuspensions
                .TagWith("Chat suspension by id, tracked so it can be lifted")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == suspensionId);

            if (suspension is null || !SchedulingAccess.CanManageCompany(scope, suspension.CompanyId))
            {
                return Result<bool>.Fail("That suspension isn't available.");
            }

            if (!scope.IsAdmin && suspension.UserId == userId)
            {
                return Result<bool>.Fail("You can't lift your own suspension. Another manager or an admin needs to.");
            }

            suspension.LiftedUtc = Now;
            suspension.LiftedByUserId = userId;
            await ctx.SaveChangesAsync();

            _logger.LogInformation("{UserId} lifted chat suspension {SuspensionId}", userId, suspensionId);

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to lift chat suspension {SuspensionId}", suspensionId);
            return Result<bool>.Fail($"Couldn't lift the suspension: {ex.Message}");
        }
    }

    public async Task<Result<int>> CountOpenForNavAsync(LocationScope scope, string? viewerUserId)
    {
        try
        {
            if ((!scope.IsAdmin && !scope.IsManager) || scope.LocationId is not int locationId)
            {
                return Result<int>.Ok(0);
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            IQueryable<ChatReport> open = ctx.ChatReports
                .AsNoTracking()
                .TagWith("Open chat reports at a location, counted for the review badge")
                .TagWithCallSite()
                .Where(x => x.LocationId == locationId && x.Status == ChatReportStatus.Open);

            // Reports about the manager themselves are for someone else to review.
            if (!scope.IsAdmin && viewerUserId is not null)
            {
                open = open.Where(x => x.ReportedUserId != viewerUserId);
            }

            return Result<int>.Ok(await open.CountAsync());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count open chat reports");
            return Result<int>.Fail($"Failed to count reports: {ex.Message}");
        }
    }

    // ---- Channels --------------------------------------------------------------------------

    public async Task<Result<List<ChatChannelAdminView>>> GetChannelsAsync(LocationScope scope)
    {
        try
        {
            if (!scope.IsAdmin && !scope.IsManager)
            {
                return Result<List<ChatChannelAdminView>>.Fail("Only managers can look after channels.");
            }

            DateTime now = Now;
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            List<Location> locations = await ChatChannels.TenantLocations(ctx)
                .TagWith("Active locations with their companies, to list the chat channels")
                .TagWithCallSite()
                .Include(x => x.Company)
                .Where(x => x.IsActive && (scope.IsAdmin || x.Id == scope.LocationId))
                .OrderBy(x => x.CompanyId).ThenBy(x => x.Name)
                .ToListAsync();

            List<ChatConversation> channels = [];

            // Company channels are the Admins' to look after.
            if (scope.IsAdmin)
            {
                foreach (Company company in locations.Select(x => x.Company!).Where(x => x is not null).DistinctBy(x => x.Id))
                {
                    channels.Add(await ChatChannels.GetOrCreateCompanyChannelAsync(ctx, company, now));
                }
            }

            foreach (Location location in locations)
            {
                channels.Add(await ChatChannels.GetOrCreateLocationChannelAsync(ctx, location, now));
            }

            // A channel nobody has opened yet has no member rows; bring them up to date so the
            // count is everyone who works there.
            foreach (ChatConversation channel in channels)
            {
                await ChatChannels.SyncMembersAsync(ctx, channel, now);
            }

            List<Guid> ids = channels.Select(x => x.Id).ToList();

            Dictionary<Guid, int> members = await ctx.ChatMembers.AsNoTracking().TagWith("Active member count per channel").TagWithCallSite()
                .Where(x => ids.Contains(x.ConversationId) && x.LeftUtc == null)
                .GroupBy(x => x.ConversationId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count);

            Dictionary<Guid, int> pinned = await ctx.ChatMessages.AsNoTracking().TagWith("Pinned message count per channel").TagWithCallSite()
                .Where(x => ids.Contains(x.ConversationId) && x.IsPinned && x.DeletedUtc == null)
                .GroupBy(x => x.ConversationId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count);

            return Result<List<ChatChannelAdminView>>.Ok(channels
                .Select(x => new ChatChannelAdminView(x, members.GetValueOrDefault(x.Id), pinned.GetValueOrDefault(x.Id)))
                .ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load chat channels");
            return Result<List<ChatChannelAdminView>>.Fail($"Failed to load channels: {ex.Message}");
        }
    }

    public async Task<Result<bool>> SetStaffCanPostAsync(LocationScope scope, Guid channelId, bool staffCanPost, string userId)
    {
        try
        {
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ChatConversation? channel = await ctx.ChatConversations
                .TagWith("Chat channel by id, tracked so its posting rule can change")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == channelId);

            if (channel is null || !ChatChannels.CanModerate(scope, channel))
            {
                return Result<bool>.Fail("That channel isn't yours to change.");
            }

            channel.StaffCanPost = staffCanPost;
            await ctx.SaveChangesAsync();

            _logger.LogInformation("{UserId} set StaffCanPost={Value} on channel {ChannelId}", userId, staffCanPost, channelId);

            List<string> members = await ctx.ChatMembers.AsNoTracking().TagWith("Active members of the channel, to tell them its settings changed").TagWithCallSite()
                .Where(x => x.ConversationId == channelId && x.LeftUtc == null)
                .Select(x => x.UserId)
                .ToListAsync();

            _eventBus.Publish(new ChatEvent(channelId, members, ChatEventKind.ConversationChanged));

            return Result<bool>.Ok(true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to change posting on channel {ChannelId}", channelId);
            return Result<bool>.Fail($"Couldn't change that: {ex.Message}");
        }
    }

    public async Task<Result<ChatMessage>> PostPinnedAsync(LocationScope scope, Guid channelId, string html, string userId)
    {
        try
        {
            ChatHtml.Cleaned? cleaned = ChatHtml.Clean(html);

            if (cleaned is null)
            {
                return Result<ChatMessage>.Fail("Write something to pin first.");
            }

            if (cleaned.Html.Length > ChatHtml.MaxHtmlLength || cleaned.Text.Length > ChatHtml.MaxTextLength)
            {
                return Result<ChatMessage>.Fail("That post is too long.");
            }

            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            ChatConversation? channel = await ctx.ChatConversations
                .TagWith("Chat channel by id, to post a pinned message in it")
                .TagWithCallSite()
                .FirstOrDefaultAsync(x => x.Id == channelId);

            if (channel is null || !ChatChannels.CanModerate(scope, channel))
            {
                return Result<ChatMessage>.Fail("You can't post in that channel.");
            }

            DateTime now = Now;

            ChatMessage message = new()
            {
                Id = Guid.NewGuid(),
                ConversationId = channelId,
                AuthorUserId = userId,
                BodyHtml = cleaned.Html,
                BodyText = cleaned.Text,
                CreateUtc = now,
                IsPinned = true,
                PinnedByUserId = userId,
                PinnedUtc = now
            };

            ctx.ChatMessages.Add(message);
            channel.LastMessageUtc = now;
            await ctx.SaveChangesAsync();

            List<string> members = await ChatChannels.SyncMembersAsync(ctx, channel, now);

            try
            {
                await ChatChannels.NotifyPinnedAsync(ctx, _notifications, channel, message, members, userId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Posted pinned message {MessageId} but couldn't queue its notifications", message.Id);
            }

            _logger.LogInformation("{UserId} posted a pinned message in channel {ChannelId}", userId, channelId);
            _eventBus.Publish(new ChatEvent(channelId, members, ChatEventKind.MessagePosted));

            return Result<ChatMessage>.Ok(message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to post a pinned message in channel {ChannelId}", channelId);
            return Result<ChatMessage>.Fail($"Couldn't post it: {ex.Message}");
        }
    }

    public async Task<Result<List<ChatRemovalView>>> GetRecentRemovalsAsync(LocationScope scope)
    {
        try
        {
            if (!scope.IsAdmin && !scope.IsManager)
            {
                return Result<List<ChatRemovalView>>.Ok([]);
            }

            DateTime since = Now.AddDays(-30);
            await using ApplicationDbContext ctx = await _factory.CreateDbContextAsync();

            var removed = await ctx.ChatMessages
                .AsNoTracking()
                .TagWith("Messages removed by someone other than their author in the last 30 days")
                .TagWithCallSite()
                .Where(x => x.DeletedUtc > since && x.DeletedByUserId != null && x.DeletedByUserId != x.AuthorUserId
                    && ((scope.IsAdmin && (x.Conversation!.Kind == ChatConversationKind.LocationChannel || x.Conversation.Kind == ChatConversationKind.CompanyChannel))
                        || (x.Conversation!.Kind == ChatConversationKind.LocationChannel && x.Conversation.LocationId == scope.LocationId)))
                .OrderByDescending(x => x.DeletedUtc)
                .Take(50)
                .Select(x => new { Channel = x.Conversation!.Name, x.AuthorUserId, x.DeletedByUserId, x.CreateUtc, x.DeletedUtc })
                .ToListAsync();

            List<string> people = removed.SelectMany(x => new[] { x.AuthorUserId, x.DeletedByUserId! }).Distinct().ToList();
            Dictionary<string, string> names = await ctx.Users.AsNoTracking().TagWith("Names of the authors and the people who removed their messages").TagWithCallSite()
                .Where(x => people.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => RotaNames.For(x));

            return Result<List<ChatRemovalView>>.Ok(removed
                .Select(x => new ChatRemovalView(x.Channel ?? "Channel", names.GetValueOrDefault(x.AuthorUserId, "Someone"),
                    names.GetValueOrDefault(x.DeletedByUserId!, "A manager"), x.CreateUtc, x.DeletedUtc!.Value))
                .ToList());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load recent chat removals");
            return Result<List<ChatRemovalView>>.Fail($"Failed to load removals: {ex.Message}");
        }
    }

    // Managers look after their own location's channel; Admins every channel.
    // The report without its navigation to the live message and conversation, so nothing beyond
    // the snapshot can reach a page by accident.
    private static ChatReport StripConversation(ChatReport report)
    {
        report.Message = null;
        return report;
    }
}
