using System.Text.Json;
using Lanyard.Infrastructure.DataAccess;
using Lanyard.Infrastructure.Enum;
using Lanyard.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;

namespace Lanyard.Tests.Integration;

[TestClass]
public class AgentChatToolsTests : AgentWorkTestBase
{
    [TestInitialize]
    public Task Setup() => TurnOnAsync(CompanyFeature.Chat);

    [TestMethod]
    public async Task DirectMessage_ReachesThePersonAndNobodyElse()
    {
        (string annaId, McpClient anna) = await SignInAsync("chatanna", "Staff");
        await using McpClient _a = anna;
        (string benId, McpClient ben) = await SignInAsync("chatbob", "Staff");
        await using McpClient _b = ben;
        (_, McpClient admin) = await SignInAsync("chatadmin", "Admin");
        await using McpClient _c = admin;

        JsonElement sent = await CallAsync(anna, "lanyard_chat_send", new { text = "Swap <b>Friday</b>?", toUserId = benId });
        Guid conversation = Id(sent, "conversationId");
        JsonElement read = await CallAsync(ben, "lanyard_chat_read", new { conversationId = conversation });
        Assert.AreEqual("Swap <b>Friday</b>?", Items(read, "messages").Single().GetProperty("text").GetString(), "Text is sent as typed, never as HTML.");
        await WithDbAsync(async (ctx, _) => Assert.IsFalse((await ctx.ChatMessages.SingleAsync(x => x.AuthorUserId == annaId)).BodyHtml.Contains("<b>")));

        // Not even an Admin reads a conversation they aren't in, or touches what's in it.
        Guid message = Id(sent, "messageId");
        await RefusalAsync(admin, "lanyard_chat_read", new { conversationId = conversation });
        await RefusalAsync(admin, "lanyard_chat_send", new { conversationId = conversation, text = "Hello" });
        await RefusalAsync(admin, "lanyard_chat_remove_message", new { messageId = message });
        await RefusalAsync(ben, "lanyard_chat_edit_message", new { messageId = message, text = "Changed" });
        await RefusalAsync(ben, "lanyard_chat_delete_message", new { messageId = message });

        await CallAsync(ben, "lanyard_chat_set_blocked", new { userId = annaId, blocked = true });
        await RefusalAsync(anna, "lanyard_chat_send", new { conversationId = conversation, text = "Hello?" });
    }

    [TestMethod]
    public async Task ReportedMessage_IsSeenByManagersOnly_AndCanBeDealtWith()
    {
        (string authorId, McpClient author) = await SignInAsync("chatauthor", "Staff");
        await using McpClient _a = author;
        (string reporterId, McpClient reporter) = await SignInAsync("chatreporter", "Staff");
        await using McpClient _r = reporter;
        (_, McpClient manager) = await SignInAsync("chatmanager", "Manager");
        await using McpClient _m = manager;

        Guid message = Id(await CallAsync(author, "lanyard_chat_send", new { text = "Something rude", toUserId = reporterId }), "messageId");
        await CallAsync(reporter, "lanyard_chat_report_message", new { messageId = message, reason = "Harassment" });

        await AssertNoToolsAsync(reporter, "lanyard_chat_reports", "lanyard_chat_resolve_report", "lanyard_chat_suspensions", "lanyard_chat_channels");
        await RefusalAsync(reporter, "lanyard_chat_reports");

        JsonElement report = Items(await CallAsync(manager, "lanyard_chat_reports"), "reports").Single();
        Assert.AreEqual("Something rude", report.GetProperty("message").GetString());
        await RefusalAsync(manager, "lanyard_chat_reports", new { locationId = Wisbech });
        await RefusalAsync(manager, "lanyard_chat_resolve_report", new { reportId = Id(report), suspendDays = 1 });
        await CallAsync(manager, "lanyard_chat_resolve_report", new { reportId = Id(report), suspend = true, suspendDays = 1 });
        await RefusalAsync(author, "lanyard_chat_send", new { text = "Again", toUserId = reporterId });

        Guid suspension = Id(Items(await CallAsync(manager, "lanyard_chat_suspensions"), "suspensions").Single());
        await CallAsync(manager, "lanyard_chat_lift_suspension", new { suspensionId = suspension });
        await CallAsync(author, "lanyard_chat_send", new { text = "Sorry", toUserId = reporterId });
        await WithDbAsync(async (ctx, _) => Assert.AreEqual(authorId, (await ctx.ChatSuspensions.SingleAsync()).UserId));
    }

    // The Chat page updates which channels someone is in when it opens, so an agent has to as well.
    [TestMethod]
    public async Task Channels_AreTheOnesWhereThePersonWorksNow()
    {
        ChatConversation wisbech = new() { Id = Guid.NewGuid(), CompanyId = ApplicationDbContext.SeedPlay2DayCompanyId, Kind = ChatConversationKind.LocationChannel, LocationId = Wisbech, Name = "Wisbech team", IsActive = true };
        (string userId, McpClient staff) = await SignInAsync("chatmover", "Staff");
        await using McpClient _s = staff;
        await WithDbAsync(async (ctx, _) =>
        {
            ctx.ChatConversations.Add(wisbech);
            ctx.ChatMembers.Add(new ChatMember { ConversationId = wisbech.Id, UserId = userId, JoinedUtc = DateTime.UtcNow.AddDays(-30) });
            await ctx.SaveChangesAsync();
        });

        await RefusalAsync(staff, "lanyard_chat_read", new { conversationId = wisbech.Id });
        JsonElement[] mine = Items(await CallAsync(staff, "lanyard_chat_conversations"), "conversations");
        Assert.AreEqual(2, mine.Length, "Their location's channel and the company's.");
        Assert.IsFalse(mine.Any(x => Id(x) == wisbech.Id));
    }
}
