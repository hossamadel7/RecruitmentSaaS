using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;

namespace RecruitmentSaaS.Services;

/// <summary>
/// A chat must never stall with the AI and lose the lead: a stuck or silent AI chat goes to a salesperson, once.
/// Nothing here gives chats to the AI; only the lead distribution settings (توزيع الليدز) do that, at intake.
/// </summary>
public sealed class AiStalledChatService(IServiceScopeFactory scopes,
    ILogger<AiStalledChatService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), ct);
        while (!ct.IsCancellationRequested)
        {
            try { await ReturnStalledBatchAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Stalled AI chat check failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    /// <summary>Unanswered customer message for this long while the AI holds the chat: it is stuck (send failure,
    /// waiting on an Admin answer, paused agent, an error, or AI replies switched off), so a salesperson takes it.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);
    /// <summary>The AI got the chat this long ago, never wrote, and the customer hasn't written since.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(30);

    /// <summary>Owner's rule: a chat must never stall with the AI and lose the lead. Whatever the cause, a stuck or
    /// silent AI chat goes to a salesperson.</summary>
    internal static async Task<List<(Guid ConversationId, bool Stuck)>> FindStalledAsync(RecruitmentCrmContext db, Guid tenant,
        DateTime now, CancellationToken ct)
    {
        var stuckBefore = now - StuckAfter; var silentBefore = now - SilentAfter;
        var reaction = (byte)WhatsAppMessageType.Reaction;
        var rows = await db.AiLeadAssignments.AsNoTracking()
            .Where(a => a.TenantId == tenant && a.EndedAt == null)
            .Select(a => new
            {
                a.ConversationId, a.StartedAt,
                LastIn = db.WhatsAppMessages.Where(m => m.ConversationId == a.ConversationId && m.Direction == 1 && m.MessageType != reaction)
                    .Max(m => (DateTime?)m.CreatedAt),
                LastOut = db.WhatsAppMessages.Where(m => m.ConversationId == a.ConversationId && m.Direction == 2)
                    .Max(m => (DateTime?)m.CreatedAt),
                AiWrote = db.WhatsAppMessages.Any(m => m.ConversationId == a.ConversationId && m.SenderAiSalesAgentId != null)
            })
            .Where(x => (x.LastIn != null && x.LastIn < stuckBefore && (x.LastOut == null || x.LastOut < x.LastIn)) ||
                        (!x.AiWrote && x.StartedAt < silentBefore && (x.LastIn == null || x.LastIn < x.StartedAt)))
            .OrderBy(x => x.StartedAt).Take(20).ToListAsync(ct);
        return rows.Select(x => (x.ConversationId, x.LastIn != null && (x.LastOut == null || x.LastOut < x.LastIn))).ToList();
    }

    private async Task ReturnStalledBatchAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RecruitmentCrmContext>();
        var controls = scope.ServiceProvider.GetRequiredService<AiSalesControlService>();
        if (!controls.Options.Enabled || controls.Options.TenantId == Guid.Empty) return;
        var chats = await FindStalledAsync(db, controls.Options.TenantId, DateTime.UtcNow, ct);
        foreach (var x in chats)
        {
            var stuck = x.Stuck;
            try
            {
                await controls.HandOffToSalesAsync(x.ConversationId,
                    stuck ? "AI left the customer's message unanswered; handed to sales." : "AI never wrote in this chat; handed to sales.", ct,
                    stuck ? $"المحادثة اتحولت لفريق المبيعات لأن رسالة العميل فضلت من غير رد أكتر من {StuckAfter.TotalMinutes:0} دقايق"
                          : "المحادثة اتحولت لفريق المبيعات لأن المساعد الافتراضي ماكلمش العميل");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not hand stalled AI chat {ConversationId} to sales", x.ConversationId);
            }
        }
    }
}
