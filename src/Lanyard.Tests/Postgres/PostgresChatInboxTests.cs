using Lanyard.Application.Services.Chat;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.DTO;
using Lanyard.Infrastructure.DTO.Chat;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Lanyard.Tests.Services.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.Postgres;

// The chat inbox on Postgres: "latest message per conversation" (GroupBy + OrderBy + First, which
// Postgres runs as a window function) and the unread counts (a join on each member's read marker,
// grouped by conversation).
[TestClass]
[TestCategory(PostgresTestDatabase.Category)]
public class PostgresChatInboxTests
{
    [TestMethod]
    public async Task Inbox_ShowsEachConversationsLatestMessage_AndUnreadCounts()
    {
        await using PostgresTestDatabase db = await PostgresTestDatabase.CreateAsync();

        (Company company, Location location) = await SchedulingTestHelpers.SeedCompanyAsync(db.Options);
        UserProfile amy = await SchedulingTestHelpers.SeedUserAsync(db.Options, location, "Amy");
        UserProfile tom = await SchedulingTestHelpers.SeedUserAsync(db.Options, location, "Tom");
        UserProfile priya = await SchedulingTestHelpers.SeedUserAsync(db.Options, location, "Priya");

        TestClock clock = new(new DateTime(2026, 9, 25, 10, 0, 0, DateTimeKind.Utc));
        ChatService chat = new(SchedulingTestHelpers.GetFactory(db.Options), new RecordingNotificationDispatcher(),
            new ChatEventBus(), new ChatPresence(), clock, NullLogger<ChatService>.Instance);

        ChatConversation withTom = (await chat.GetOrCreateDirectAsync(amy.Id, company.Id, tom.Id)).Data!;
        ChatConversation withPriya = (await chat.GetOrCreateDirectAsync(amy.Id, company.Id, priya.Id)).Data!;

        async Task SendAsync(UserProfile from, ChatConversation to, string text)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Result<ChatMessage> sent = await chat.SendAsync(from.Id, to.Id, $"<p>{text}</p>");
            Assert.IsTrue(sent.IsSuccess, sent.Error);
        }

        await SendAsync(tom, withTom, "First from Tom");
        await SendAsync(tom, withTom, "Second from Tom");
        await SendAsync(priya, withPriya, "Hi from Priya");

        // Amy reads Priya's, then Priya writes again; Amy's own reply never counts as unread.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.IsTrue((await chat.MarkReadAsync(amy.Id, withPriya.Id)).IsSuccess);
        await SendAsync(amy, withPriya, "Hello Priya");
        await SendAsync(priya, withPriya, "Latest from Priya");

        Result<List<ChatInboxItem>> inbox = await chat.GetInboxAsync(amy.Id);

        Assert.IsTrue(inbox.IsSuccess, inbox.Error);
        List<ChatInboxItem> direct = [.. inbox.Data!.Where(x => x.Kind == ChatConversationKind.Direct)];
        Assert.HasCount(2, direct);

        // Newest conversation first.
        Assert.AreEqual(withPriya.Id, direct[0].ConversationId);
        StringAssert.Contains(direct[0].Preview, "Latest from Priya");
        Assert.AreEqual(1, direct[0].UnreadCount);

        Assert.AreEqual(withTom.Id, direct[1].ConversationId);
        StringAssert.Contains(direct[1].Preview, "Second from Tom");
        Assert.AreEqual(2, direct[1].UnreadCount);

        Result<int> total = await chat.GetUnreadTotalAsync(amy.Id);
        Assert.IsTrue(total.IsSuccess, total.Error);
        Assert.AreEqual(3, total.Data);
    }
}
