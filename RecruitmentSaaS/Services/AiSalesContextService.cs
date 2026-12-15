using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RecruitmentSaaS.Services;

public sealed record AiContextMessage(Guid Id, string Speaker, string Type, string Text, DateTime At,
    Guid? VoiceTurnId = null, long? VoiceVersion = null, Guid[]? RecordingIds = null);
public sealed record AiContextFact(Guid Id, long Version, AiKnowledgeKind Kind, string Title, string Content, DateTime ValidUntil);
public sealed record AiCustomerContext(string? Name, byte? Age, string? Profession, byte? LeadStatus, DateTime? AppointmentDate,
    string ReviewedSummary, long MemoryVersion, AiCustomerMemoryDetails? ReviewedDetails = null);
public sealed record AiSalesContext(AiCustomerContext Customer, AiContextMessage[] RecentMessages, AiContextFact[] Knowledge,
    string? Language = null, string? SalesStage = null, string DestinationCountry = "غير محدد");

/// <summary>Permitted CRM reads are composed by the server; the model cannot choose an arbitrary lead or SQL.</summary>
public sealed class AiSalesContextService(RecruitmentCrmContext db, AiSemanticKnowledgeService? semantic = null,
    Microsoft.Extensions.Options.IOptions<AiAdminLearningOptions>? adminOptions = null)
{
    public async Task<AiSalesContext> ReadAsync(Guid tenant, WhatsAppConversation chat, CancellationToken ct)
    {
        var lead = chat.LeadId == null ? null : await db.Leads.AsNoTracking().SingleAsync(l => l.Id == chat.LeadId, ct);
        var memory = await db.AiCustomerMemories.AsNoTracking().SingleOrDefaultAsync(m => m.ConversationId == chat.Id && m.TenantId == tenant, ct);
        var messages = await db.WhatsAppMessages.AsNoTracking().Where(m => m.ConversationId == chat.Id &&
            (m.Direction == (byte)MessageDirection.Incoming || m.Status == (byte)MessageStatus.Sent || m.Status == (byte)MessageStatus.Delivered || m.Status == (byte)MessageStatus.Read))
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(20)
            .Select(m => new { m.Id, m.Direction, m.MessageType, m.TextBody, m.CreatedAt }).ToListAsync(ct);
        var messageIds = messages.Select(m => m.Id).ToArray();
        var reviewed = await db.AiVoiceParts.AsNoTracking().Where(p => messageIds.Contains(p.MessageId))
            .Join(db.AiVoiceTurns.AsNoTracking().Where(t => t.TenantId == tenant && t.ConversationId == chat.Id && t.Status == AiVoiceStatus.Reviewed),
                p => p.TurnId, t => t.Id, (p, t) => new { p.MessageId, Turn = t }).ToListAsync(ct);
        var turnIds = reviewed.Select(r => r.Turn.Id).Distinct().ToArray();
        var references = await db.AiVoiceParts.AsNoTracking().Where(p => turnIds.Contains(p.TurnId)).Select(p => new { p.TurnId, p.MessageId }).ToListAsync(ct);
        var emitted = new HashSet<Guid>(); var entries = new List<AiContextMessage>();
        // Iterate newest first so a grouped recording occupies its final message's position.
        foreach (var m in messages)
        {
            var voice = reviewed.FirstOrDefault(r => r.MessageId == m.Id)?.Turn;
            if (voice != null && m.Direction == (byte)MessageDirection.Incoming && m.MessageType == (byte)WhatsAppMessageType.Audio)
            {
                if (emitted.Add(voice.Id)) entries.Add(new(m.Id, "customer", "TranscribedAudio", Redact(voice.ReviewedText), m.CreatedAt,
                    voice.Id, voice.Version, references.Where(r => r.TurnId == voice.Id).Select(r => r.MessageId).Order().ToArray()));
            }
            else if (m.Direction == (byte)MessageDirection.Incoming && m.MessageType == (byte)WhatsAppMessageType.Audio && !string.IsNullOrWhiteSpace(m.TextBody))
                entries.Add(new(m.Id, "customer", "TranscribedAudio", Redact(Trim(m.TextBody, 600)), m.CreatedAt)); // automatic voice-note text
            else entries.Add(new(m.Id, m.Direction == (byte)MessageDirection.Incoming ? "customer" : "staff_or_script",
                ((WhatsAppMessageType)m.MessageType).ToString(), m.MessageType == (byte)WhatsAppMessageType.Text ? Redact(Trim(m.TextBody, 600)) : "[Media awaits staff review]", m.CreatedAt));
        }
        var history = entries.AsEnumerable().Reverse().ToArray();
        var query = history.LastOrDefault(m => m.Speaker == "customer" && m.Type is "Text" or "TranscribedAudio" && !string.IsNullOrWhiteSpace(m.Text))?.Text ?? "";
        var retrievalQuery = string.Join(" ", history.Where(m => m.Speaker == "customer" && m.Type is "Text" or "TranscribedAudio").TakeLast(5).Select(m => m.Text));
        var terms = Regex.Matches(IntakeScript.Normalize(retrievalQuery), @"[\p{L}]{2,}").Select(m => m.Value).Distinct().Take(30).ToArray();
        var now = DateTime.UtcNow;
        // Bounded local lexical retrieval. Approved facts and playbook styles stay separate in the prompt.
        // All of the company's WhatsApp numbers share one knowledge base, whichever number the fact was approved on.
        var candidates = (await db.AiSalesKnowledge.AsNoTracking().Where(k => k.TenantId == tenant
            && k.Status == AiKnowledgeStatus.Approved && k.ValidFrom <= now && k.ValidUntil > now)
            .OrderByDescending(k => k.ApprovedAt).Take(semantic?.CandidateLimit ?? 500).ToListAsync(ct))
            .DistinctBy(k => (k.Kind, IntakeScript.Normalize(k.Title), IntakeScript.Normalize(k.Content))).ToList();
        var destinationCountry = ResolveDestinationCountry(lead?.InterestedCountry, lead?.Age ?? chat.IntakeAge);
        // A country-specific offer must never leak into a different destination's conversation.
        // Neutral company/office facts remain available to every destination.
        candidates = candidates.Where(k => MatchesDestination(k.Title + " " + k.Content, destinationCountry)).ToList();
        var ranked = semantic == null ? candidates.OrderByDescending(k => terms.Count(t => IntakeScript.Normalize(k.Title + " " + k.Content).Contains(t)))
            .ThenByDescending(k => k.ApprovedAt).ToArray() : (await semantic.RankAsync(tenant, chat.WhatsAppAccountId,
                AiLearningSourceService.Redact(retrievalQuery, [lead?.FullName, chat.IntakeName]), candidates.ToArray(), ct)).Select(x => x.Knowledge).ToArray();
        var knowledge = ranked.Where(k => k.Kind == AiKnowledgeKind.Fact).Take(6)
            .Concat(ranked.Where(k => k.Kind == AiKnowledgeKind.Playbook).Take(2))
            .Select(k => new AiContextFact(k.Id, k.Version, k.Kind, k.Title, Redact(k.Content), k.ValidUntil)).ToArray();
        if (adminOptions?.Value is { Enabled: true, PrivateRoutingEnabled: true } admin && admin.ApprovedAccountIds.Contains(chat.WhatsAppAccountId))
        {
            var last = history.LastOrDefault();
            var answer = last?.Speaker != "customer" ? null : await db.AiAdminClarifications.AsNoTracking().Where(r => r.TenantId == tenant &&
                r.ConversationId == chat.Id && r.CustomerMessageId == last.Id && r.AgentId == chat.AssignedAiSalesAgentId &&
                (r.State == AiAdminRequestState.Validated || r.State == AiAdminRequestState.ReviewReady) && r.ValidatedById != null && r.AnswerValidUntil > now &&
                db.AiAdminChannels.Any(c => c.Id == r.ChannelId && !c.Paused && c.VerifiedAt != null && c.AdminUserId == r.ValidatedById &&
                    db.Users.Any(u => u.Id == c.AdminUserId && u.IsActive && u.Role == 1)))
                .FirstOrDefaultAsync(ct);
            if (answer != null) knowledge = new[] { new AiContextFact(answer.Id, 1, AiKnowledgeKind.Fact,
                "ADMIN_CUSTOMER_ONLY: verified answer for this customer question only", Redact(answer.Answer), answer.AnswerValidUntil) }
                .Concat(knowledge.Take(5)).ToArray();
        }
        return new(new(Redact(Trim(string.IsNullOrWhiteSpace(lead?.FullName) ? chat.IntakeName : lead.FullName, 100)), lead?.Age ?? chat.IntakeAge,
            Redact(Trim(string.IsNullOrWhiteSpace(lead?.InterestedJobTitle) ? chat.IntakeJob : lead.InterestedJobTitle, 100)), lead?.Status, lead?.AppointmentDate,
            Redact(memory?.ReviewedSummary ?? ""), memory?.Version ?? 0,
            memory == null ? null : AiCustomerMemoryDetails.Read(memory.ReviewedDetailsJson).ForModel()), history, knowledge,
            AiSalesLanguage.Detect(query), ((LeadStage)chat.LeadStage).ToString(), destinationCountry);
    }

    internal static string ResolveDestinationCountry(string? configuredCountry, byte? age)
    {
        // Age decides first: Turkey takes only 45+, so anyone younger is sold Oman even when the
        // lead came from a Turkey ad or its form said Turkey. The configured country only fills in a missing age.
        if (age is < 45) return "عمان";
        if (age is >= 45) return "تركيا";
        var normalized = IntakeScript.Normalize(configuredCountry ?? "");
        if (normalized.Contains("عمان")) return "عمان";
        if (normalized.Contains("تركيا")) return "تركيا";
        return "غير محدد";
    }

    internal static bool MatchesDestination(string text, string destinationCountry)
    {
        if (destinationCountry == "غير محدد") return true;
        var normalized = IntakeScript.Normalize(text);
        var mentioned = new[] { (Token: "تركيا", Country: "تركيا"), (Token: "عمان", Country: "عمان"),
            (Token: "السعوديه", Country: "السعودية"), (Token: "ارمينيا", Country: "أرمينيا") }
            .Where(x => normalized.Contains(x.Token)).Select(x => x.Country).Distinct().ToArray();
        if (mentioned.Length == 0) return true;
        if (!mentioned.Contains(destinationCountry)) return false;
        // Only Oman and Turkey are routed destinations, so those two must never mix in one entry.
        // Other countries named next to the lead's own (e.g. "no Saudi offers") are scope context, not a second market.
        return !mentioned.Any(c => c != destinationCountry && c is "تركيا" or "عمان");
    }

    public static string Fingerprint(AiSalesContext context) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(context))));
    private static string Trim(string? value, int max) => (value ?? "")[..Math.Min(value?.Length ?? 0, max)];
    public static string Redact(string value)
    {
        value = Regex.Replace(value, @"[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}", "[email removed]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return Regex.Replace(value, @"(?<!\p{N})(?:\+?\p{N}[\s()-]*){8,}(?!\p{N})", "[number removed]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
