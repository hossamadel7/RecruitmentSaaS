using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RecruitmentSaaS.Services;

public sealed record AiControlResult(Guid ConversationId, long OwnershipVersion);

public sealed class AiSalesControlService(RecruitmentCrmContext db, IOptions<AiSalesOptions> options,
    IOptions<AiSalesEngineOptions>? engine = null)
{
    public AiSalesOptions Options => options.Value;
    public void RequireEnabled()
    {
        if (!Options.Enabled || Options.TenantId == Guid.Empty)
            throw new AiSalesValidation("AI Sales is disabled or its deployment tenant is not configured.");
    }

    public async Task<AiControlResult> AssignAsync(Guid? leadId, Guid conversationId, Guid agentId,
        Guid? actorId, long expectedVersion, string reason, string requestKey, CancellationToken ct,
        bool conversationOnly = false, string? sourceReference = null)
    {
        RequireEnabled(); ValidateRequest(reason, requestKey);
        if (actorId == null && string.IsNullOrWhiteSpace(sourceReference)) throw new AiSalesValidation("System assignment requires an approval source.");
        if (sourceReference?.Length > 500) throw new AiSalesValidation("Approval source exceeds its limit.");
        var fingerprint = Fingerprint(new { action = "assign", leadId, conversationId, agentId, actorId, expectedVersion, reason, conversationOnly, sourceReference });
        await using var requestLock = await ConversationLock.AcquireAsync(db, "request:" + Options.TenantId + ":" + requestKey, ct);
        var replay = await ReplayAsync(requestKey, fingerprint, ct); if (replay != null) return replay;
        await using var agentLock = await ConversationLock.AcquireAsync(db, "agent:" + agentId, ct);
        await using var leadLock = await ConversationLock.AcquireAsync(db, "ai-lead:" + leadId, ct);
        await using var chatLock = await ConversationLock.AcquireAsync(db, "conversation:" + conversationId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var agent = await db.AiSalesAgents.SingleOrDefaultAsync(a => a.Id == agentId && a.TenantId == Options.TenantId, ct)
            ?? throw new AiSalesValidation("Agent unavailable.");
        if (agent.Mode != AiSalesMode.Shadow) throw new AiSalesValidation("Select a shadow-mode agent first.");
        var lead = leadId == null ? null : await db.Leads.SingleOrDefaultAsync(l => l.Id == leadId, ct) ?? throw new AiSalesValidation("Lead unavailable.");
        var chat = await db.WhatsAppConversations.Include(c => c.WhatsAppAccount).SingleOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new AiSalesValidation("Conversation unavailable.");
        if (chat.LeadId != leadId || lead == null && !conversationOnly || lead != null && (lead.IsConverted || lead.IsDuplicate || lead.Status is 6 or 7 or 8 or 9))
            throw new AiSalesValidation("Select an eligible, linked lead and conversation.");
        if (chat.WhatsAppAccountId != agent.WhatsAppAccountId || !chat.WhatsAppAccount.IsActive)
            throw new AiSalesValidation("Agent and conversation account must match and be active.");
        var team = lead?.TeamManagerId;
        if (team == null && lead?.AssignedSalesId != null)
            team = await db.Users.Where(u => u.Id == lead.AssignedSalesId).Select(u => u.ManagerId).SingleAsync(ct);
        var accountTeam = await WhatsAppScope.TeamOfAccountAsync(db, chat.WhatsAppAccountId, ct);
        if ((!conversationOnly && team != agent.TeamManagerId) || accountTeam != agent.TeamManagerId)
            throw new AiSalesValidation("Lead, account and agent must belong to the same team scope.");
        if ((lead?.AssignedAiSalesAgentId != null && lead.AssignedAiSalesAgentId != agent.Id) ||
            (chat.AssignedAiSalesAgentId != null && chat.AssignedAiSalesAgentId != agent.Id) ||
            leadId != null && await db.AiLeadAssignments.AnyAsync(a => a.LeadId == leadId && a.EndedAt == null && (!conversationOnly || !a.ConversationOnly), ct))
            throw new AiSalesConflict("Already AI assigned; take over or release the current assignment first.");
        if (!conversationOnly && await db.WhatsAppConversations.AnyAsync(c => c.LeadId == leadId && c.Id != conversationId, ct))
            throw new AiSalesValidation("Multiple conversations require human review before this pilot assignment.");
        if (await db.AiLeadAssignments.CountAsync(a => a.AgentId == agentId && a.EndedAt == null, ct) >= agent.MaxActiveConversations)
            throw new AiSalesConflict("Agent active assignment limit reached.");
        var control = await GetControlAsync(chat, ct);
        CheckVersion(control, expectedVersion);
        db.AiLeadAssignments.Add(new()
        {
            TenantId = Options.TenantId, LeadId = lead?.Id, ConversationId = chat.Id, AgentId = agent.Id,
            AssignedById = actorId, PreviousSalesId = lead?.AssignedSalesId,
            PreviousConversationSalesId = chat.AssignedSalesAgentId, Reason = reason.Trim(),
            ConversationOnly = conversationOnly, SourceReference = sourceReference
        });
        if (!conversationOnly && lead != null) { lead.AssignedAiSalesAgentId = agent.Id; lead.AssignedSalesId = null; lead.UpdatedAt = DateTime.UtcNow; }
        chat.AssignedAiSalesAgentId = agent.Id; chat.AssignedSalesAgentId = null;
        chat.PendingTeamManagerId = agent.TeamManagerId;
        chat.UpdatedAt = DateTime.UtcNow;
        Change(control, agent.Paused ? ConversationControllerMode.Paused :
            engine?.Value.CanReplyAutomatically(chat.Id, agent.Id) == true ? ConversationControllerMode.Assisted :
            chat.IntakeStatus == (byte)IntakeStatus.Collecting ? ConversationControllerMode.Intake : ConversationControllerMode.Assisted,
            actorId, "AssignedShadow", reason);
        // Seed known intake fields only from actual lead values. Do not reset the intake state.
        chat.IntakeName ??= string.IsNullOrWhiteSpace(lead?.FullName) ? null : lead.FullName;
        chat.IntakeAge ??= lead?.Age;
        chat.IntakeJob ??= lead?.InterestedJobTitle;
        var result = RecordRequest(requestKey, fingerprint, control);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return result;
    }

    public async Task<AiControlResult> ControlAsync(Guid conversationId, Guid? actorId, long expectedVersion,
        string action, string reason, string requestKey, CancellationToken ct, string? sourceReference = null)
    {
        ValidateRequest(reason, requestKey);
        if (action is not ("takeover" or "resume" or "release")) throw new AiSalesValidation("Unknown control action.");
        if (action == "resume") RequireEnabled();
        if (actorId == null && string.IsNullOrWhiteSpace(sourceReference)) throw new AiSalesValidation("System control requires an approval source.");
        if (sourceReference?.Length > 500) throw new AiSalesValidation("Approval source exceeds its limit.");
        var fingerprint = Fingerprint(new { action, conversationId, actorId, expectedVersion, reason, sourceReference });
        await using var requestLock = await ConversationLock.AcquireAsync(db, "request:" + Options.TenantId + ":" + requestKey, ct);
        var replay = await ReplayAsync(requestKey, fingerprint, ct); if (replay != null) return replay;
        await using var chatLock = await ConversationLock.AcquireAsync(db, "conversation:" + conversationId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chat = await db.WhatsAppConversations.SingleOrDefaultAsync(c => c.Id == conversationId, ct)
            ?? throw new AiSalesValidation("Conversation unavailable.");
        var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == conversationId && c.TenantId == Options.TenantId, ct)
            ?? throw new AiSalesValidation("No AI control record.");
        CheckVersion(control, expectedVersion);
        if (action == "resume")
        {
            var agent = await db.AiSalesAgents.SingleOrDefaultAsync(a => a.Id == chat.AssignedAiSalesAgentId && a.TenantId == Options.TenantId, ct);
            if (agent == null || agent.Paused || agent.Mode != AiSalesMode.Shadow)
                throw new AiSalesValidation("The assigned agent is unavailable for shadow operation.");
            Change(control, ConversationControllerMode.Assisted, actorId, "ResumedShadow", reason);
        }
        else
        {
            await TakeOverLockedAsync(chat, actorId, reason, ct);
            if (action == "release" && !await ReleaseLockedAsync(chat, actorId, reason, ct))
                throw new AiSalesValidation("No active assignment.");
        }
        var result = RecordRequest(requestKey, fingerprint, control);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return result;
    }

    /// <summary>Ends the AI assignment and hands the chat back to its former human owner (if still active).
    /// Caller holds the conversation lock. Returns false when there was no active assignment.</summary>
    public async Task<bool> ReleaseLockedAsync(WhatsAppConversation chat, Guid? actorId, string reason, CancellationToken ct)
    {
        var assignment = await db.AiLeadAssignments.SingleOrDefaultAsync(a => a.ConversationId == chat.Id && a.EndedAt == null, ct);
        if (assignment == null) return false;
        var agent = await db.AiSalesAgents.SingleAsync(a => a.Id == assignment.AgentId, ct);
        var previousLead = await ActiveUserAsync(assignment.PreviousSalesId, agent.TeamManagerId, ct);
        var previousChat = assignment.ConversationOnly
            ? await db.Users.Where(u => u.Id == assignment.PreviousConversationSalesId && u.IsActive).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct)
            : await ActiveUserAsync(assignment.PreviousConversationSalesId, agent.TeamManagerId, ct);
        var lead = assignment.LeadId == null ? null : await db.Leads.SingleOrDefaultAsync(l => l.Id == assignment.LeadId, ct);
        if (!assignment.ConversationOnly && lead != null) { lead.AssignedAiSalesAgentId = null; lead.AssignedSalesId = previousLead; }
        chat.AssignedAiSalesAgentId = null; chat.AssignedSalesAgentId = previousChat;
        assignment.EndedAt = DateTime.UtcNow;
        if (previousChat != null) chat.PendingTeamManagerId = null;
        var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == chat.Id && c.TenantId == Options.TenantId, ct);
        if (control != null) Change(control, ConversationControllerMode.Human, actorId, "ReleasedToHumanWorkflow", reason);
        return true;
    }

    /// <summary>
    /// The AI couldn't answer (handoff draft or a failed generation): end its assignment and give the chat to a
    /// salesperson, its former owner when still active, otherwise the next one in the team's (or company's) rotation.
    /// Returns the salesperson's id, or null when the chat was no longer with the AI or nobody could take it.
    /// </summary>
    public async Task<Guid?> HandOffToSalesAsync(Guid conversationId, string reason, CancellationToken ct, string? activity = null)
    {
        await using var chatLock = await ConversationLock.AcquireAsync(db, "conversation:" + conversationId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chat = await db.WhatsAppConversations.SingleOrDefaultAsync(c => c.Id == conversationId, ct);
        if (chat?.AssignedAiSalesAgentId == null) return null;
        var salesId = await HandOffToSalesLockedAsync(chat, reason, activity, ct);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return salesId;
    }

    /// <summary>The body of <see cref="HandOffToSalesAsync"/> for a chat the AI holds. The caller holds the
    /// conversation lock and transaction, and saves.</summary>
    public async Task<Guid?> HandOffToSalesLockedAsync(WhatsAppConversation chat, string reason, string? activity, CancellationToken ct)
    {
        var team = await db.AiSalesAgents.Where(a => a.Id == chat.AssignedAiSalesAgentId).Select(a => a.TeamManagerId).SingleOrDefaultAsync(ct);
        await TakeOverLockedAsync(chat, null, reason, ct);
        if (!await ReleaseLockedAsync(chat, null, reason, ct)) { chat.AssignedAiSalesAgentId = null; }
        var lead = chat.LeadId == null ? null : await db.Leads.SingleOrDefaultAsync(l => l.Id == chat.LeadId, ct);
        var salesId = chat.AssignedSalesAgentId ?? lead?.AssignedSalesId ?? await NextInRotationAsync(team, ct);
        GiveToSalesperson(chat, lead, salesId, activity ?? "المساعد الافتراضي حوّل المحادثة لفريق المبيعات لأنه معرفش يرد");
        return salesId;
    }

    /// <summary>
    /// A chat left with nobody (no salesperson, no AI, no team leader waiting) after its AI assignment ended: give it to
    /// the salesperson who had it before the AI when still active, otherwise the next one in the AI's team rotation.
    /// Returns the salesperson's id, or null when the chat already has someone or nobody could take it.
    /// </summary>
    public async Task<Guid?> AssignOwnerlessAfterAiAsync(Guid conversationId, string activity, CancellationToken ct)
    {
        await using var chatLock = await ConversationLock.AcquireAsync(db, "conversation:" + conversationId, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var chat = await db.WhatsAppConversations.SingleOrDefaultAsync(c => c.Id == conversationId, ct);
        if (chat == null || chat.AssignedSalesAgentId != null || chat.AssignedAiSalesAgentId != null || chat.PendingTeamManagerId != null)
            return null;
        var last = await db.AiLeadAssignments.Where(a => a.ConversationId == chat.Id)
            .OrderByDescending(a => a.StartedAt).FirstOrDefaultAsync(ct);
        if (last == null || last.EndedAt == null) return null;
        var team = await db.AiSalesAgents.Where(a => a.Id == last.AgentId).Select(a => a.TeamManagerId).SingleOrDefaultAsync(ct);
        var lead = chat.LeadId == null ? null : await db.Leads.SingleOrDefaultAsync(l => l.Id == chat.LeadId, ct);
        var salesId = await ActiveUserAsync(last.PreviousConversationSalesId, team, ct)
            ?? await ActiveUserAsync(lead?.AssignedSalesId ?? last.PreviousSalesId, team, ct)
            ?? await NextInRotationAsync(team, ct);
        // Nobody to take it: the team leader sees it waiting instead of nobody at all. Without a team, try again later.
        if (salesId == null && team == null) return null;
        if (salesId == null) chat.PendingTeamManagerId = team;
        GiveToSalesperson(chat, lead, salesId, activity);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return salesId;
    }

    private Task<Guid?> NextInRotationAsync(Guid? team, CancellationToken ct) => team != null
        ? LeadDistributor.NextTeleSalesAsync(db, db.Users.Where(u => u.ManagerId == team || u.TeamMemberships.Any(m => m.ManagerId == team)),
            LeadDistributor.TeamScope(team.Value), ct)
        : LeadDistributor.NextTeleSalesAsync(db, db.Users, LeadDistributor.AllScope, ct);

    private void GiveToSalesperson(WhatsAppConversation chat, Lead? lead, Guid? salesId, string activity)
    {
        if (salesId != null)
        {
            chat.AssignedSalesAgentId = salesId; chat.PendingTeamManagerId = null;
            if (lead != null && lead.AssignedAiSalesAgentId == null) lead.AssignedSalesId ??= salesId;
        }
        chat.UpdatedAt = DateTime.UtcNow;
        if (lead != null)
            db.LeadActivities.Add(new LeadActivity
            {
                Id = Guid.NewGuid(), LeadId = lead.Id, ActivityType = 8, ActorType = 2, CreatedAt = DateTime.UtcNow,
                Description = activity + (salesId != null ? "" : "، ومفيش موظف مبيعات متاح يستلمها")
            });
    }

    /// <summary>
    /// After an AI reply is sent, move the lead forward (never back): جديد → تم التواصل; the customer answered the AI →
    /// استجاب; asked about salary, cost, papers, address or applying, or said they'll come → مهتم. Appointment and later
    /// statuses (5+) stay with sales. Returns the new status, or null when nothing changed.
    /// </summary>
    public async Task<byte?> AdvanceLeadStatusAfterAiReplyAsync(Guid conversationId, Guid incomingMessageId, CancellationToken ct)
    {
        await using var chatLock = await ConversationLock.AcquireAsync(db, "conversation:" + conversationId, ct);
        var chat = await db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(c => c.Id == conversationId, ct);
        var lead = chat?.LeadId == null ? null : await db.Leads.SingleOrDefaultAsync(l => l.Id == chat.LeadId, ct);
        if (lead == null || lead.Status >= 4 || lead.IsConverted || lead.IsDuplicate) return null;
        var incoming = await db.WhatsAppMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == incomingMessageId, ct);
        if (incoming == null) return null;
        byte target = 2;
        if (await db.WhatsAppMessages.AnyAsync(m => m.ConversationId == conversationId && m.SenderAiSalesAgentId != null &&
                m.CreatedAt < incoming.CreatedAt, ct)) target = 3;
        if (ShowsInterest(IntakeScript.Normalize(incoming.TextBody))) target = 4;
        if (target <= lead.Status) return null;
        string Name(byte s) => s switch { 1 => "جديد", 2 => "تم التواصل", 3 => "استجاب", 4 => "مهتم", _ => s.ToString() };
        var now = DateTime.UtcNow;
        db.LeadActivities.Add(new LeadActivity
        {
            Id = Guid.NewGuid(), LeadId = lead.Id, ActivityType = 4, ActorType = 2, CreatedAt = now,
            Description = $"تغيير الحالة من {Name(lead.Status)} إلى {Name(target)} (تلقائي من المساعد الافتراضي)"
        });
        lead.Status = target; lead.UpdatedAt = now; lead.LastContactedAt = now;
        await db.SaveChangesAsync(ct);
        return target;
    }

    /// <summary>Salary, cost, papers, address/visit or applying questions, or saying they'll come. Takes normalized text.</summary>
    internal static bool ShowsInterest(string text) => System.Text.RegularExpressions.Regex.IsMatch(text,
        @"راتب|مرتب|الماهيه|تكلف|السعر|بكام|المبلغ|فلوس|الرسوم|مصاريف|العقد|اوراق|الورق|المطلوب|مطلوب ايه|عنوان|العنوان|فين المكتب|مكانكم|لوكيشن|اقدم|التقديم|اتقدم|اسافر امتي|هاجي|هجيلكم|هاجيلكم|هنزل|هعدي|هروح المكتب|جاي بكره|جاي النهارده|ميعاد");

    // Caller holds the conversation lock. Also used for ordinary staff sends and mobile-app echoes.
    public async Task TakeOverLockedAsync(WhatsAppConversation chat, Guid? actorId, string reason, CancellationToken ct)
    {
        var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == chat.Id, ct);
        if (control != null)
        {
            var lead = chat.LeadId == null ? null : await db.Leads.FindAsync(new object[] { chat.LeadId.Value }, ct);
            control.HandoffSummary = $"Name: {chat.IntakeName ?? lead?.FullName ?? "unknown"}; Age: {chat.IntakeAge ?? lead?.Age}; Profession: {chat.IntakeJob ?? lead?.InterestedJobTitle ?? "unknown"}; Lead status: {lead?.Status}; Appointment: {lead?.AppointmentDate:yyyy-MM-dd HH:mm}. Verified vacancy: not established by Phase 1.";
            if (control.HandoffSummary.Length > 2000) control.HandoffSummary = control.HandoffSummary[..2000];
            Change(control, ConversationControllerMode.Human, actorId, "HumanTakeover", reason);
            await db.AiOutboundIntents.Where(i => i.ConversationId == chat.Id && (i.State == "Blocked" || i.State == "Queued"))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, "Invalidated"), ct);
        }
        if (chat.IntakeStatus == (byte)IntakeStatus.Collecting) chat.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;
    }

    public async Task CompleteIntakeLockedAsync(WhatsAppConversation chat, CancellationToken ct)
    {
        var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == chat.Id, ct);
        if (control?.Controller == ConversationControllerMode.Intake)
            Change(control, ConversationControllerMode.Assisted, null, "IntakeCompleted", "Existing intake data retained; shadow only.");
    }

    /// <summary>
    /// Gives the lead's chat to the active AI attached to this WhatsApp number. Callers decide when: the lead
    /// distribution settings (توزيع الليدز) chose the AI for this lead, or the lead already belongs to the AI.
    /// The caller owns the conversation lock and transaction (the intake completion path).
    /// </summary>
    public async Task<AiSalesAgent?> TryAssignAiLockedAsync(Lead lead, WhatsAppConversation chat,
        string reason, string sourceReference, CancellationToken ct)
    {
        if (!Options.Enabled || Options.TenantId == Guid.Empty ||
            lead.IsConverted || lead.IsDuplicate || lead.Status is 6 or 7 or 8 or 9 ||
            await db.WhatsAppContacts.AsNoTracking().AnyAsync(c => c.Id == chat.ContactId && c.IsBlocked, ct))
            return null;

        var preferredAgentId = chat.AssignedAiSalesAgentId ?? lead.AssignedAiSalesAgentId;
        var agent = preferredAgentId != null
            ? await db.AiSalesAgents.SingleOrDefaultAsync(a => a.Id == preferredAgentId &&
                a.TenantId == Options.TenantId && a.WhatsAppAccountId == chat.WhatsAppAccountId &&
                !a.Paused && a.Mode == AiSalesMode.Shadow, ct)
            : await db.AiSalesAgents
                .Where(a => a.TenantId == Options.TenantId && a.WhatsAppAccountId == chat.WhatsAppAccountId &&
                    !a.Paused && a.Mode == AiSalesMode.Shadow)
                .OrderBy(a => a.CreatedAt)
                .FirstOrDefaultAsync(ct);
        if (agent == null) return null;

        var current = await db.AiLeadAssignments.SingleOrDefaultAsync(a =>
            a.TenantId == Options.TenantId && a.ConversationId == chat.Id && a.EndedAt == null, ct);
        if (current == null)
        {
            if (await db.AiLeadAssignments.CountAsync(a => a.AgentId == agent.Id && a.EndedAt == null, ct) >= agent.MaxActiveConversations)
                return null;
            db.AiLeadAssignments.Add(new AiLeadAssignment
            {
                TenantId = Options.TenantId, LeadId = lead.Id, ConversationId = chat.Id, AgentId = agent.Id,
                PreviousSalesId = lead.AssignedSalesId, PreviousConversationSalesId = chat.AssignedSalesAgentId,
                Reason = reason, SourceReference = sourceReference
            });
        }
        else if (current.AgentId != agent.Id)
        {
            return null;
        }

        lead.AssignedAiSalesAgentId = agent.Id;
        lead.AssignedSalesId = null;
        lead.UpdatedAt = DateTime.UtcNow;
        chat.AssignedAiSalesAgentId = agent.Id;
        chat.AssignedSalesAgentId = null;
        chat.PendingTeamManagerId = agent.TeamManagerId;
        chat.UpdatedAt = DateTime.UtcNow;
        chat.IntakeName ??= string.IsNullOrWhiteSpace(lead.FullName) ? null : lead.FullName;
        chat.IntakeAge ??= lead.Age;
        chat.IntakeJob ??= lead.InterestedJobTitle;

        var control = await GetControlAsync(chat, ct);
        if (control.Controller != ConversationControllerMode.Assisted)
            Change(control, ConversationControllerMode.Assisted, null, "AutomaticallyAssigned", reason);
        return agent;
    }

    public async Task PauseAgentConversationsAsync(Guid agentId, Guid actorId, CancellationToken ct)
    {
        // The caller holds the agent lock and transaction. These locks share the same
        // advisory key as session locks and remain held until the settings commit.
        var ids = await db.WhatsAppConversations.Where(c => c.AssignedAiSalesAgentId == agentId).OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            await ConversationLock.LockTransactionAsync(db, "conversation:" + id, ct);
            var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == id && c.TenantId == Options.TenantId, ct);
            if (control == null || control.Controller == ConversationControllerMode.Human) continue;
            Change(control, ConversationControllerMode.Paused, actorId, "AgentPaused", "Administrator paused or disabled the agent.");
            var chat = await db.WhatsAppConversations.SingleAsync(c => c.Id == id, ct);
            if (chat.IntakeStatus == (byte)IntakeStatus.Collecting) chat.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;
            await db.AiOutboundIntents.Where(i => i.ConversationId == id && (i.State == "Blocked" || i.State == "Queued"))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, "Invalidated"), ct);
        }
    }

    private async Task<Guid?> ActiveUserAsync(Guid? id, Guid? teamId, CancellationToken ct) => id != null &&
        await db.Users.AnyAsync(u => u.Id == id && u.IsActive && (u.Role == 3 || u.Role == 8)
            && (u.ManagerId == teamId || u.TeamMemberships.Any(m => m.ManagerId == teamId)), ct) ? id : null;
    private async Task<ConversationControl> GetControlAsync(WhatsAppConversation chat, CancellationToken ct)
    {
        var control = await db.ConversationControls.SingleOrDefaultAsync(c => c.ConversationId == chat.Id, ct);
        if (control != null)
        {
            if (control.TenantId != Options.TenantId) throw new AiSalesValidation("Invalid deployment scope.");
            return control;
        }
        control = new() { ConversationId = chat.Id, TenantId = Options.TenantId, OwnershipVersion = 0 };
        db.ConversationControls.Add(control); return control;
    }
    private void Change(ConversationControl control, ConversationControllerMode controller, Guid? actorId, string action, string reason)
    {
        control.Controller = controller; control.OwnershipVersion++; control.LastActorId = actorId;
        control.Reason = reason.Trim(); control.UpdatedAt = DateTime.UtcNow;
        db.AiControlAudits.Add(new() { TenantId = control.TenantId, ConversationId = control.ConversationId,
            ActorId = actorId, Event = action, Reason = control.Reason, OwnershipVersion = control.OwnershipVersion });
    }
    private static void CheckVersion(ConversationControl control, long expected)
    {
        if (expected < 0 || control.OwnershipVersion != expected) throw new AiSalesConflict("Control changed. Refresh before retrying.");
    }
    private static void ValidateRequest(string reason, string key)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) throw new AiSalesValidation("Reason is required (maximum 500 characters).");
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128) throw new AiSalesValidation("Idempotency-Key is required (maximum 128 characters).");
    }
    private static string Fingerprint(object request) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request))));
    private async Task<AiControlResult?> ReplayAsync(string key, string fingerprint, CancellationToken ct)
    {
        var previous = await db.AiControlRequests.FindAsync(new object[] { Options.TenantId, key }, ct);
        if (previous == null) return null;
        if (previous.Fingerprint != fingerprint) throw new AiSalesConflict("Idempotency key was already used for another request.");
        return new(previous.ResourceId, previous.Version);
    }
    private AiControlResult RecordRequest(string key, string fingerprint, ConversationControl control)
    {
        db.AiControlRequests.Add(new() { TenantId = Options.TenantId, Key = key, Fingerprint = fingerprint,
            ResourceId = control.ConversationId, Version = control.OwnershipVersion });
        return new(control.ConversationId, control.OwnershipVersion);
    }
}
