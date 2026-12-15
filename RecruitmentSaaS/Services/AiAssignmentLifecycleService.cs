using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;

namespace RecruitmentSaaS.Services;

/// <summary>
/// Ends inactive AI ownership without deleting the conversation or its memory. Nothing gives the chat
/// back to the AI afterwards; only the lead distribution settings route a new lead to it.
/// </summary>
public sealed class AiAssignmentLifecycleService(IServiceScopeFactory scopes,
    ILogger<AiAssignmentLifecycleService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        while (!ct.IsCancellationRequested)
        {
            var expired = 0;
            try { expired = await ExpireBatchAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Automatic AI assignment expiry failed"); }
            await Task.Delay(expired >= 200 ? TimeSpan.FromSeconds(2) : TimeSpan.FromMinutes(5), ct);
        }
    }

    private async Task<int> ExpireBatchAsync(CancellationToken ct)
    {
        using var discoveryScope = scopes.CreateScope();
        var discoveryDb = discoveryScope.ServiceProvider.GetRequiredService<RecruitmentCrmContext>();
        var controls = discoveryScope.ServiceProvider.GetRequiredService<AiSalesControlService>();
        if (!controls.Options.Enabled || controls.Options.TenantId == Guid.Empty) return 0;
        var hours = discoveryScope.ServiceProvider.GetRequiredService<IOptions<AiSalesEngineOptions>>()
            .Value.AssignmentInactivityHours;
        var cutoff = DateTime.UtcNow.AddHours(-hours);
        var candidates = await discoveryDb.AiLeadAssignments.AsNoTracking()
            .Where(a => a.TenantId == controls.Options.TenantId && a.EndedAt == null)
            .Join(discoveryDb.WhatsAppConversations.AsNoTracking(), a => a.ConversationId, c => c.Id,
                (a, c) => new { a.Id, a.ConversationId, LastActivity = c.LastMessageAt ?? a.StartedAt })
            .Where(x => x.LastActivity < cutoff)
            .OrderBy(x => x.LastActivity).Take(200).ToArrayAsync(ct);

        var expired = 0;
        foreach (var candidate in candidates)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RecruitmentCrmContext>();
            await using var gate = await ConversationLock.AcquireAsync(db, "conversation:" + candidate.ConversationId, ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var assignment = await db.AiLeadAssignments.SingleOrDefaultAsync(a => a.Id == candidate.Id && a.EndedAt == null, ct);
            if (assignment == null) { await tx.CommitAsync(ct); continue; }
            var chat = await db.WhatsAppConversations.SingleAsync(c => c.Id == assignment.ConversationId, ct);
            if ((chat.LastMessageAt ?? assignment.StartedAt) >= cutoff) { await tx.CommitAsync(ct); continue; }

            var now = DateTime.UtcNow;
            assignment.EndedAt = now;
            var lead = assignment.LeadId is Guid leadId
                ? await db.Leads.SingleOrDefaultAsync(l => l.Id == leadId, ct)
                : null;
            if (lead?.AssignedAiSalesAgentId == assignment.AgentId)
            {
                lead.AssignedAiSalesAgentId = null;
                lead.UpdatedAt = now;
            }
            if (chat.AssignedAiSalesAgentId == assignment.AgentId)
            {
                chat.AssignedAiSalesAgentId = null;
                chat.PendingTeamManagerId = null;
                chat.UpdatedAt = now;
            }

            var control = await db.ConversationControls.SingleOrDefaultAsync(c =>
                c.ConversationId == chat.Id && c.TenantId == assignment.TenantId, ct);
            if (control != null)
            {
                control.Controller = ConversationControllerMode.Human;
                control.OwnershipVersion++;
                control.LastActorId = null;
                control.Reason = $"AI assignment expired after {hours} hours without activity.";
                control.UpdatedAt = now;
                db.AiControlAudits.Add(new AiControlAudit
                {
                    TenantId = assignment.TenantId,
                    ConversationId = chat.Id,
                    Event = "AssignmentExpiredInactive",
                    Reason = control.Reason,
                    OwnershipVersion = control.OwnershipVersion,
                    CreatedAt = now
                });
            }
            await db.AiOutboundIntents.Where(i => i.ConversationId == chat.Id &&
                    (i.State == "Blocked" || i.State == "Queued"))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, "Invalidated"), ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            expired++;
        }
        if (expired > 0) logger.LogInformation("Expired {Count} inactive AI assignments after {Hours} hours", expired, hours);
        return expired;
    }
}
