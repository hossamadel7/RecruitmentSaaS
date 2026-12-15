using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;

namespace RecruitmentSaaS.Services;

/// <summary>
/// Continuously applies the approved age rule to new and existing linked WhatsApp leads:
/// under the configured threshold belongs to the AI sales agent for that WhatsApp number.
/// Leads without a WhatsApp conversation are picked up as soon as their conversation is linked.
/// </summary>
public sealed class AiUnderAgeAssignmentService(IServiceScopeFactory scopes,
    ILogger<AiUnderAgeAssignmentService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), ct);
        while (!ct.IsCancellationRequested)
        {
            try { await AssignBatchAsync(ct); await ReturnIneligibleBatchAsync(ct); await ReturnStalledBatchAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Automatic under-age AI assignment failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    /// <summary>
    /// Chats the AI holds whose lead the owner's rule gives to sales (20–40 not from a Turkey ad, or under 20) go
    /// back to a salesperson. Catches chats assigned under the older "everyone under 45" rule.
    /// </summary>
    internal static Task<List<Guid>> FindIneligibleAsync(RecruitmentCrmContext db, Guid tenant, CancellationToken ct) =>
        db.AiLeadAssignments.AsNoTracking()
            .Where(a => a.TenantId == tenant && a.EndedAt == null && a.LeadId != null &&
                db.Leads.Any(l => l.Id == a.LeadId && l.Age != null &&
                    !((l.Age >= 41 && l.Age <= 44) || (l.Age >= 20 && l.Age <= 44 && l.AdCountry == "تركيا"))))
            .OrderBy(a => a.StartedAt).Select(a => a.ConversationId).Take(20).ToListAsync(ct);

    private async Task ReturnIneligibleBatchAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RecruitmentCrmContext>();
        var controls = scope.ServiceProvider.GetRequiredService<AiSalesControlService>();
        if (!controls.Options.Enabled || controls.Options.TenantId == Guid.Empty) return;
        var ids = await FindIneligibleAsync(db, controls.Options.TenantId, ct);
        foreach (var id in ids)
        {
            try
            {
                await controls.HandOffToSalesAsync(id, "Owner's age rule: this lead belongs to human sales.", ct,
                    "المحادثة رجعت لفريق المبيعات حسب قاعدة السن (المساعد الافتراضي بيتعامل مع 41–44 أو 20–44 من إعلان تركيا بس)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not return {ConversationId} to sales", id);
            }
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

    private async Task AssignBatchAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RecruitmentCrmContext>();
        var controls = scope.ServiceProvider.GetRequiredService<AiSalesControlService>();
        if (!controls.Options.Enabled || controls.Options.TenantId == Guid.Empty) return;
        var engine = scope.ServiceProvider.GetRequiredService<IOptions<AiSalesEngineOptions>>().Value;
        var routingSince = engine.UnderAgeRoutingSinceUtc;
        // This is a routing rule for new leads, not a bulk ownership migration of historical CRM data.
        if (routingSince == null) return;
        var activeSince = DateTime.UtcNow.AddHours(-engine.AssignmentInactivityHours);

        var threshold = await db.LeadFormSettings.AsNoTracking()
            .Select(s => (byte?)s.SeniorAgeThreshold).FirstOrDefaultAsync(ct) ?? 45;
        if (threshold == 0) threshold = 45;

        var candidates = await db.WhatsAppConversations.AsNoTracking()
            .Where(c => c.LeadId != null && c.Lead != null && c.Lead.Age != null && c.Lead.Age < threshold &&
                // Same rule as AiSalesControlService.AiHandlesAge: 41–44, or 20–44 from a Turkey ad.
                ((c.Lead.Age >= 41 && c.Lead.Age <= 44) || (c.Lead.Age >= 20 && c.Lead.Age <= 44 && c.Lead.AdCountry == "تركيا")) &&
                c.Lead.CreatedAt >= routingSince.Value &&
                c.LastMessageAt >= activeSince &&
                c.AssignedAiSalesAgentId == null &&
                !c.Lead.IsConverted && !c.Lead.IsDuplicate && c.Lead.Status != 6 && c.Lead.Status != 7 &&
                c.Lead.Status != 8 && c.Lead.Status != 9 && !c.Contact.IsBlocked)
            .Where(c => db.AiSalesAgents.Any(a => a.TenantId == controls.Options.TenantId &&
                a.WhatsAppAccountId == c.WhatsAppAccountId && !a.Paused && a.Mode == AiSalesMode.Shadow))
            .OrderBy(c => c.CreatedAt)
            .Select(c => new
            {
                ConversationId = c.Id,
                LeadId = c.LeadId!.Value,
                AgentId = c.Lead!.AssignedAiSalesAgentId ?? db.AiSalesAgents.Where(a => a.TenantId == controls.Options.TenantId &&
                        a.WhatsAppAccountId == c.WhatsAppAccountId && !a.Paused && a.Mode == AiSalesMode.Shadow)
                    .OrderBy(a => a.CreatedAt).Select(a => a.Id).First(),
                Version = db.ConversationControls.Where(x => x.ConversationId == c.Id)
                    .Select(x => (long?)x.OwnershipVersion).FirstOrDefault() ?? 0
            })
            .Take(50)
            .ToListAsync(ct);

        foreach (var item in candidates)
        {
            try
            {
                await controls.AssignAsync(item.LeadId, item.ConversationId, item.AgentId, null,
                    item.Version, $"Automatic AI routing: lead is under age {threshold}.",
                    $"under45:{item.ConversationId}:{item.Version}", ct,
                    sourceReference: "Approved age-routing rule");
            }
            catch (AiSalesConflict) { }
            catch (AiSalesValidation ex)
            {
                logger.LogWarning("Skipped under-age AI assignment for {ConversationId}: {Reason}",
                    item.ConversationId, ex.Message);
            }
        }
    }
}
