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
            try { await AssignBatchAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Automatic under-age AI assignment failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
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
