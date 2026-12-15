using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Models.Entities;
using RecruitmentSaaS.Services;
using Xunit;

namespace RecruitmentSaaS.Tests;

public sealed partial class FoundationTests
{
    private async Task<Seed> AssignedToAiAsync()
    {
        var s = await SeedAsync(); await using var db = fixture.Create();
        await Control(db, s).AssignAsync(s.Lead, s.Chat, s.Agent, s.Admin, 0, "Stalled chat check", "stall-assign:" + s.Chat, default);
        return s;
    }

    private async Task AddMessageAsync(Guid chat, byte direction, DateTime at, byte type = (byte)WhatsAppMessageType.Text)
    {
        await using var db = fixture.Create();
        var account = await db.WhatsAppConversations.Where(c => c.Id == chat).Select(c => c.WhatsAppAccountId).SingleAsync();
        db.WhatsAppMessages.Add(new() { Id = Guid.NewGuid(), ConversationId = chat, WhatsAppAccountId = account,
            Direction = direction, MessageType = type,
            MessageSource = direction == 1 ? (byte)MessageSource.Customer : (byte)MessageSource.CloudApi,
            Status = (byte)MessageStatus.Received, TextBody = "x", CreatedAt = at, WhatsAppTimestamp = at });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_customer_message_left_unanswered_by_the_AI_for_ten_minutes_is_found_as_stuck()
    {
        var s = await AssignedToAiAsync();
        await AddMessageAsync(s.Chat, 1, DateTime.UtcNow.AddMinutes(-12));
        await using var db = fixture.Create();
        var tenant = await db.AiLeadAssignments.Where(a => a.ConversationId == s.Chat).Select(a => a.TenantId).SingleAsync();
        var found = await AiUnderAgeAssignmentService.FindStalledAsync(db, tenant, DateTime.UtcNow, default);
        Assert.Contains(found, x => x.ConversationId == s.Chat && x.Stuck);
    }

    [Fact]
    public async Task An_answered_message_or_a_bare_reaction_is_not_stuck()
    {
        var s = await AssignedToAiAsync();
        await AddMessageAsync(s.Chat, 1, DateTime.UtcNow.AddMinutes(-12));
        await AddMessageAsync(s.Chat, 2, DateTime.UtcNow.AddMinutes(-11));
        await AddMessageAsync(s.Chat, 1, DateTime.UtcNow.AddMinutes(-10.5), (byte)WhatsAppMessageType.Reaction);
        await using var db = fixture.Create();
        var tenant = await db.AiLeadAssignments.Where(a => a.ConversationId == s.Chat).Select(a => a.TenantId).SingleAsync();
        var found = await AiUnderAgeAssignmentService.FindStalledAsync(db, tenant, DateTime.UtcNow, default);
        Assert.DoesNotContain(found, x => x.ConversationId == s.Chat);
    }

    [Fact]
    public async Task A_chat_the_AI_never_wrote_in_for_thirty_minutes_is_found_as_silent()
    {
        var s = await AssignedToAiAsync();
        await using var db = fixture.Create();
        var tenant = await db.AiLeadAssignments.Where(a => a.ConversationId == s.Chat).Select(a => a.TenantId).SingleAsync();
        Assert.DoesNotContain(await AiUnderAgeAssignmentService.FindStalledAsync(db, tenant, DateTime.UtcNow, default), x => x.ConversationId == s.Chat);
        var later = await AiUnderAgeAssignmentService.FindStalledAsync(db, tenant, DateTime.UtcNow.AddMinutes(31), default);
        Assert.Contains(later, x => x.ConversationId == s.Chat && !x.Stuck);
    }

    [Fact]
    public async Task An_AI_chat_whose_lead_is_outside_41_to_44_is_returned_to_sales_and_logged()
    {
        var s = await AssignedToAiAsync();   // the seeded lead is 48: not the AI's under the owner's rule
        await using (var db = fixture.Create())
        {
            var tenant = await db.AiLeadAssignments.Where(a => a.ConversationId == s.Chat).Select(a => a.TenantId).SingleAsync();
            Assert.Contains(s.Chat, await AiUnderAgeAssignmentService.FindIneligibleAsync(db, tenant, default));
            Assert.NotNull(await Control(db, s).HandOffToSalesAsync(s.Chat, "test", default, "رجعت للمبيعات"));
        }
        await using (var db = fixture.Create())
        {
            var chat = await db.WhatsAppConversations.SingleAsync(c => c.Id == s.Chat);
            Assert.Null(chat.AssignedAiSalesAgentId);
            Assert.NotNull(chat.AssignedSalesAgentId);
            Assert.False(await db.AiLeadAssignments.AnyAsync(a => a.ConversationId == s.Chat && a.EndedAt == null));
            Assert.True(await db.LeadActivities.AnyAsync(a => a.LeadId == s.Lead && a.Description.StartsWith("رجعت للمبيعات")));
        }
    }
}
