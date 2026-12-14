using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;
using System.Text.RegularExpressions;

namespace RecruitmentSaaS.Services
{
    /// <summary>
    /// Turns a raw Meta WhatsApp Cloud API webhook payload into Contact / Conversation / Message rows.
    /// Kept separate from the controller so the routing, idempotency and handoff-matching logic can be
    /// exercised directly in tests without going through HTTP.
    /// </summary>
    public interface IWhatsAppWebhookProcessor
    {
        Task ProcessAsync(JObject payload, CancellationToken ct = default);
    }

    public class WhatsAppWebhookProcessor : IWhatsAppWebhookProcessor
    {
        private static readonly Regex HandoffRefPattern = new(@"REF-[A-Z0-9]{6}", RegexOptions.Compiled);

        internal sealed record WhatsAppAdReferral(
            string? SourceId,
            string? ClickId,
            string? SourceType,
            string? SourceUrl,
            string? Headline,
            string? Body,
            string? MediaType);

        private readonly RecruitmentCrmContext _context;
        private readonly IInboxRealtimeNotifier _notifier;
        private readonly ILogger<WhatsAppWebhookProcessor> _logger;

        private readonly IWhatsAppCloudApiService _cloudApi;

        private readonly INotificationService _notifications;
        private readonly AiIntakeService _aiIntake;
        private readonly AiIntakeQueue _aiQueue;
        private readonly AiSalesControlService _controls;
        private readonly AiVoiceService _voice;
        private readonly AiAdminLearningService? _adminLearning;

        public WhatsAppWebhookProcessor(
            RecruitmentCrmContext context,
            IInboxRealtimeNotifier notifier,
            ILogger<WhatsAppWebhookProcessor> logger,
            IWhatsAppCloudApiService cloudApi,
            INotificationService notifications,
            AiIntakeService aiIntake,
            AiIntakeQueue aiQueue, AiSalesControlService controls, AiVoiceService voice, AiAdminLearningService? adminLearning = null)
        {
            _notifications = notifications;
            _aiIntake = aiIntake;
            _aiQueue = aiQueue;
            _controls = controls;
            _voice = voice;
            _adminLearning = adminLearning;
            _context = context;
            _notifier = notifier;
            _logger = logger;
            _cloudApi = cloudApi;
        }

        public async Task ProcessAsync(JObject payload, CancellationToken ct = default)
        {
            var entries = payload["entry"] as JArray ?? new JArray();

            foreach (var entry in entries)
            {
                var changes = entry["changes"] as JArray ?? new JArray();

                foreach (var change in changes)
                {
                    var value = change["value"];
                    if (value == null) continue;

                    var phoneNumberId = value["metadata"]?["phone_number_id"]?.ToString();
                    if (string.IsNullOrWhiteSpace(phoneNumberId))
                        continue;

                    var account = await _context.WhatsAppAccounts
                        .FirstOrDefaultAsync(a => a.PhoneNumberId == phoneNumberId, ct);

                    if (account == null)
                    {
                        _logger.LogWarning("Webhook referenced unknown PhoneNumberId={PhoneNumberId}. Ignoring.", phoneNumberId);
                        continue;
                    }

                    // Manually-added accounts start as Pending; a delivered webhook proves the subscription works
                    if (account.WebhookSubscriptionStatus != (byte)WebhookSubscriptionStatus.Subscribed)
                    {
                        account.WebhookSubscriptionStatus = (byte)WebhookSubscriptionStatus.Subscribed;
                        account.UpdatedAt = DateTime.UtcNow;
                        await _context.SaveChangesAsync(ct);
                    }

                    var contactsJ = value["contacts"] as JArray ?? new JArray();
                    var messagesJ = value["messages"] as JArray ?? new JArray();
                    var statusesJ = value["statuses"] as JArray ?? new JArray();
                    var field = change["field"]?.ToString();

                    foreach (var messageJ in messagesJ)
                        await ProcessInboundMessageAsync(account, contactsJ, messageJ, ct);

                    foreach (var statusJ in statusesJ)
                        await ProcessStatusUpdateAsync(statusJ, ct, account.Id);

                    // ── Coexistence: outgoing messages the salesperson sent from the
                    // WhatsApp Business mobile app itself, echoed back to us so the shared
                    // inbox stays in sync. Never re-sent through Cloud API — persist only.
                    if (field == "smb_message_echoes" || value["message_echoes"] is JArray)
                    {
                        var echoesJ = value["message_echoes"] as JArray ?? new JArray();
                        foreach (var echoJ in echoesJ)
                            await ProcessMessageEchoAsync(account, echoJ, ct);
                    }

                    // ── Coexistence: one-time chat history sync after onboarding.
                    // Best-effort — the exact payload shape isn't fully documented publicly,
                    // so this never lets a parsing surprise fail the whole webhook.
                    if (field == "history" || value["history"] is JArray)
                    {
                        var historyJ = value["history"] as JArray ?? new JArray();
                        foreach (var historyChunk in historyJ)
                            await ProcessHistoryChunkAsync(account, historyChunk, ct);
                    }
                }
            }
        }

        private async Task ProcessInboundMessageAsync(WhatsAppAccount account, JArray contactsJ, JToken messageJ, CancellationToken ct)
        {
            if (_adminLearning != null && messageJ is JObject adminMessage && await _adminLearning.ReceiveAsync(account.Id, adminMessage, ct)) return;
            var wamid = messageJ["id"]?.ToString();
            if (string.IsNullOrWhiteSpace(wamid))
                return;

            // Idempotency — Meta can (and will) redeliver the same webhook more than once.
            var alreadyExists = await _context.WhatsAppMessages
                .AsNoTracking()
                .AnyAsync(m => m.WhatsAppMessageId == wamid, ct);
            if (alreadyExists)
                return;

            var fromWaId = messageJ["from"]?.ToString();
            if (string.IsNullOrWhiteSpace(fromWaId))
                return;

            // "request_welcome" = the customer only opened the chat; a removed reaction has no emoji — nothing to show
            var rawType = messageJ["type"]?.ToString();
            if (rawType == "request_welcome") return;
            if (rawType == "reaction" && string.IsNullOrWhiteSpace(messageJ["reaction"]?["emoji"]?.ToString())) return;

            var profileName = contactsJ
                .FirstOrDefault(c => string.Equals(c["wa_id"]?.ToString(), fromWaId, StringComparison.OrdinalIgnoreCase))
                ?["profile"]?["name"]?.ToString();

            var now = DateTime.UtcNow;

            var contact = await FindOrCreateContactAsync(fromWaId, profileName, now, ct);
            var (conversation, isNewConversation) = await FindOrCreateConversationAsync(contact, account, now, ct, applyAccountDefault: false);
            await using var chatGate = await ConversationLock.AcquireAsync(_context, "conversation:" + conversation.Id, ct);
            if (!isNewConversation) await _context.Entry(conversation).ReloadAsync(ct);
            conversation.AssignedSalesAgentId = await ChatAssignmentPolicy.ActiveAgentAsync(_context, conversation.AssignedSalesAgentId, ct);
            await using var inboundTransaction = await _context.Database.BeginTransactionAsync(ct);

            var (messageType, textBody, mediaId) = ExtractContent(messageJ);
            var referral = ExtractAdReferral(messageJ);
            conversation.AdCountry ??= CountryRouting.Detect(referral == null ? null : referral.Headline + "\n" + referral.Body);
            Guid? referralCampaignId = null;
            if (!string.IsNullOrWhiteSpace(referral?.SourceId))
            {
                // For WhatsApp referral payloads Meta defines source_id as the Ad ID, not the
                // Campaign ID. Match only FacebookAdId so similarly-shaped IDs cannot misattribute.
                referralCampaignId = await _context.Campaigns.AsNoTracking()
                    .Where(c => c.FacebookAdId == referral.SourceId)
                    .OrderByDescending(c => c.UpdatedAt ?? c.CreatedAt)
                    .Select(c => (Guid?)c.Id)
                    .FirstOrDefaultAsync(ct);

                _logger.LogInformation(
                    "WhatsApp ad referral captured. AccountId={AccountId} Wamid={Wamid} SourceType={SourceType} SourceId={SourceId} CampaignId={CampaignId}",
                    account.Id, wamid, referral.SourceType, referral.SourceId, referralCampaignId);
            }
            var isUnsupported = !ShouldRunCustomerAutomation(messageType);
            var (unsupportedErrorCode, unsupportedErrorMessage) = isUnsupported
                ? ExtractUnsupportedDiagnostics(messageJ)
                : (null, null);
            if (isUnsupported)
            {
                _logger.LogWarning(
                    "WhatsApp unsupported inbound message. AccountId={AccountId} Wamid={Wamid} RawType={RawType} ErrorCode={ErrorCode} Details={Details}",
                    account.Id, wamid, rawType, unsupportedErrorCode, unsupportedErrorMessage);
            }

            Guid? replyToMessageId = null;
            // A reaction points at the message it reacts to
            var contextWamid = messageJ["context"]?["id"]?.ToString() ?? messageJ["reaction"]?["message_id"]?.ToString();
            if (!string.IsNullOrWhiteSpace(contextWamid))
            {
                replyToMessageId = await _context.WhatsAppMessages
                    .Where(m => m.WhatsAppMessageId == contextWamid)
                    .Select(m => (Guid?)m.Id)
                    .FirstOrDefaultAsync(ct);
            }

            var whatsAppTimestamp = ParseUnixTimestamp(messageJ["timestamp"]?.ToString()) ?? now;

            var message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversation.Id,
                WhatsAppAccountId = account.Id,
                WhatsAppMessageId = wamid,
                Direction = (byte)MessageDirection.Incoming,
                MessageType = (byte)messageType,
                MessageSource = (byte)MessageSource.Customer,
                TextBody = textBody,
                MediaId = mediaId,
                Status = (byte)MessageStatus.Received,
                ErrorCode = unsupportedErrorCode,
                ErrorMessage = unsupportedErrorMessage,
                ReferralSourceId = referral?.SourceId,
                ReferralClickId = referral?.ClickId,
                ReferralSourceType = referral?.SourceType,
                ReferralSourceUrl = referral?.SourceUrl,
                ReferralHeadline = referral?.Headline,
                ReferralBody = referral?.Body,
                ReferralMediaType = referral?.MediaType,
                ReferralCampaignId = referralCampaignId,
                ReplyToMessageId = replyToMessageId,
                WhatsAppTimestamp = whatsAppTimestamp,
                CreatedAt = now
            };
            _context.WhatsAppMessages.Add(message);

            // Meta Cloud API has no server-side contact block. Keep the inbound message only in
            // the blocked archive: no unread badge, realtime event, notification, intake or AI reply.
            if (contact.IsBlocked)
            {
                message.ErrorCode = "ContactBlocked";
                await _context.SaveChangesAsync(ct);
                await inboundTransaction.CommitAsync(ct);
                if (isNewConversation)
                {
                    _context.AuditLogs.Add(new AuditLog
                    {
                        Id = Guid.NewGuid(), ActorType = 2, EventType = "ConversationCreatedForBlockedContact",
                        EntityType = "WhatsAppConversation", EntityId = conversation.Id, CreatedAt = now
                    });
                    await _context.SaveChangesAsync(ct);
                }
                return;
            }

            conversation.UnreadCount += 1;
            conversation.LastMessageAt = whatsAppTimestamp;
            conversation.UpdatedAt = now;

            // Retain manual ownership and never treat unsupported notifications as customer text.
            await TryConnectHandoffAsync(conversation, account, fromWaId, isUnsupported ? null : textBody, now, ct);
            await ApplyReferralCampaignToLeadAsync(conversation, referralCampaignId, referral, ct);
            if (isNewConversation && conversation.AssignedAiSalesAgentId == null && conversation.PendingTeamManagerId == null)
                conversation.AssignedSalesAgentId = await ChatAssignmentPolicy.ResolveAsync(
                    _context, conversation.AssignedSalesAgentId, account.AssignedSalesAgentId, ct);
            if (!isUnsupported)
                await TryAssignDirectChatAsync(conversation, textBody, ct);

            if (!isUnsupported && conversation.AssignedAiSalesAgentId != null && !string.IsNullOrWhiteSpace(textBody))
            {
                var normalized = IntakeScript.Normalize(textBody);
                if (IntakeScript.WantsPerson(normalized) || IntakeScript.NotInterested(normalized))
                    await _controls.TakeOverLockedAsync(conversation, null, "Customer requested a person or declined further assistance.", ct);
            }

            // A new chat from someone who isn't a lead yet: the AI assistant collects name / age / job
            var aiOwnsChat = false;
            if (!isUnsupported)
            {
                try { aiOwnsChat = await _aiIntake.ClaimAsync(conversation, account, fromWaId, ct); }
                catch (Exception ex) { _logger.LogWarning(ex, "AI assistant check failed for {ConversationId}", conversation.Id); }
            }

            if (aiOwnsChat) _aiQueue.Enqueue(conversation.Id, wamid);
            await _context.SaveChangesAsync(ct);
            if (!isUnsupported)
                await _voice.QueueIncomingLockedAsync(conversation, message, ct);
            await inboundTransaction.CommitAsync(ct);

            if (isNewConversation)
            {
                _context.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    ActorType = 2, // system (DB allows 1 = user, 2 = system)
                    EventType = "ConversationCreated",
                    EntityType = "WhatsAppConversation",
                    EntityId = conversation.Id,
                    CreatedAt = now
                });
                await _context.SaveChangesAsync(ct);
            }

            await _notifier.NewMessageAsync(message, conversation.AssignedSalesAgentId);
            await _notifier.UnreadCountUpdatedAsync(conversation.Id, account.Id, conversation.UnreadCount, conversation.AssignedSalesAgentId);

            if (aiOwnsChat)
            {
                return;
            }
            if (isUnsupported)
                return;
            if (conversation.AssignedAiSalesAgentId == null) await TrySendWelcomeAsync(conversation, account, ct);
        }

        // A chat started from the registration page's "كلمنا على واتساب مباشرة" button carries
        // "(من صفحة التسجيل - <team>)" in its first message: give it to the next salesperson in that
        // team's rotation (or the general one), so it doesn't sit unassigned.
        private async Task TryAssignDirectChatAsync(WhatsAppConversation conversation, string? textBody, CancellationToken ct)
        {
            try
            {
                if (conversation.AssignedSalesAgentId != null || conversation.LeadId != null || string.IsNullOrEmpty(textBody)) return;
                if (textBody.Contains(RecruitmentSaaS.Controllers.HomeController.AiUnderAgeTag, StringComparison.Ordinal)) return;
                var at = textBody.IndexOf(RecruitmentSaaS.Controllers.HomeController.DirectWhatsAppTag, StringComparison.Ordinal);
                if (at < 0) return;

                var tail = textBody[(at + RecruitmentSaaS.Controllers.HomeController.DirectWhatsAppTag.Length)..];
                var match = System.Text.RegularExpressions.Regex.Match(tail, @"^\s*-\s*([a-z0-9-]+)");
                Guid? teamLeaderId = null;
                if (match.Success)
                {
                    var slug = match.Groups[1].Value;
                    teamLeaderId = await _context.TeamLeadForms.Where(f => f.Slug == slug).Select(f => (Guid?)f.ManagerId).FirstOrDefaultAsync(ct);
                }

                var agentId = teamLeaderId != null
                    ? await LeadDistributor.NextTeleSalesAsync(_context, _context.Users.Where(u => u.ManagerId == teamLeaderId), LeadDistributor.TeamScope(teamLeaderId.Value), ct)
                    : await LeadDistributor.NextTeleSalesAsync(_context, _context.Users, LeadDistributor.AllScope, ct);
                if (agentId == null) return;

                conversation.AssignedSalesAgentId = agentId;
                conversation.PendingTeamManagerId = null;
                await _notifications.SendAsync(agentId.Value, "محادثة واتساب جديدة من صفحة التسجيل",
                    "عميل كلمنا على واتساب مباشرة من الصفحة — اتعينت لك", link: $"/Inbox/Index?c={conversation.Id}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not assign a direct-WhatsApp chat {ConversationId}", conversation.Id);
            }
        }

        // Conversations already welcomed by this server process — the customer often sends several
        // messages at once, and each arrives as its own webhook.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> Welcomed = new();

        /// <summary>
        /// The automatic welcome from the assigned TeleSales (Admin > نموذج التسجيل). Sent once, when
        /// the customer's chat starts: WhatsApp only allows free text after the customer writes first,
        /// so this always lands inside the 24-hour window.
        /// </summary>
        private async Task TrySendWelcomeAsync(WhatsAppConversation conversation, WhatsAppAccount account, CancellationToken ct)
        {
            try
            {
                if (conversation.AssignedSalesAgentId == null) return;   // no salesperson yet — nobody to introduce
                if (await _context.WhatsAppContacts.AsNoTracking().AnyAsync(c => c.Id == conversation.ContactId && c.IsBlocked, ct)) return;

                var settings = await _context.LeadFormSettings.AsNoTracking().FirstOrDefaultAsync(ct);
                if (settings?.WelcomeMessageEnabled != true || string.IsNullOrWhiteSpace(settings.WelcomeMessage)) return;

                // Only the very first reply in this chat
                if (await _context.WhatsAppMessages.AnyAsync(m => m.ConversationId == conversation.Id
                                                               && m.Direction == (byte)MessageDirection.Outgoing, ct))
                    return;
                if (!Welcomed.TryAdd(conversation.Id, 0)) return;

                var agent = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == conversation.AssignedSalesAgentId, ct);
                if (agent == null) return;

                var customer = await _context.WhatsAppConversations.AsNoTracking()
                    .Where(c => c.Id == conversation.Id)
                    .Select(c => c.Lead != null ? c.Lead.FullName : c.Contact.Name)
                    .FirstOrDefaultAsync(ct);
                var contactWaId = await _context.WhatsAppContacts.AsNoTracking()
                    .Where(c => c.Id == conversation.ContactId).Select(c => c.WhatsAppPhoneNumber).FirstAsync(ct);

                var text = settings.WelcomeMessage
                    .Replace("{agent}", agent.DisplayNameAr)
                    .Replace("{name}", string.IsNullOrWhiteSpace(customer) ? "" : customer);

                var now = DateTime.UtcNow;
                var welcome = new WhatsAppMessage
                {
                    Id = Guid.NewGuid(),
                    ConversationId = conversation.Id,
                    WhatsAppAccountId = account.Id,
                    Direction = (byte)MessageDirection.Outgoing,
                    MessageType = (byte)WhatsAppMessageType.Text,
                    MessageSource = (byte)MessageSource.System,
                    TextBody = text,
                    Status = (byte)MessageStatus.Queued,
                    WhatsAppTimestamp = now,
                    CreatedAt = now
                };
                _context.WhatsAppMessages.Add(welcome);
                await _context.SaveChangesAsync(ct);

                var result = await _cloudApi.SendTextMessageAsync(account.PhoneNumberId, contactWaId, text, ct);
                welcome.Status = result.Success ? (byte)MessageStatus.Sent : (byte)MessageStatus.Failed;
                welcome.WhatsAppMessageId = result.WhatsAppMessageId;
                welcome.ErrorCode = result.ErrorCode;
                welcome.ErrorMessage = result.ErrorMessage;
                await _context.SaveChangesAsync(ct);

                await _notifier.NewMessageAsync(welcome, conversation.AssignedSalesAgentId, "رسالة ترحيب تلقائية");
                if (!result.Success)
                    _logger.LogWarning("Welcome message to conversation {ConversationId} failed: {Error}", conversation.Id, result.ErrorMessage);
            }
            catch (Exception ex)
            {
                // Never let the welcome break processing of the customer's own message
                _logger.LogError(ex, "Could not send the welcome message for conversation {ConversationId}", conversation.Id);
            }
        }

        private async Task<WhatsAppContact> FindOrCreateContactAsync(string waPhoneNumber, string? profileName, DateTime now, CancellationToken ct)
        {
            var contact = await _context.WhatsAppContacts
                .FirstOrDefaultAsync(c => c.WhatsAppPhoneNumber == waPhoneNumber, ct);

            if (contact == null)
            {
                contact = new WhatsAppContact
                {
                    Id = Guid.NewGuid(),
                    WhatsAppPhoneNumber = waPhoneNumber,
                    WhatsAppUserId = waPhoneNumber,
                    Name = profileName,
                    CreatedAt = now,
                    LastSeenAt = now
                };
                _context.WhatsAppContacts.Add(contact);
            }
            else
            {
                contact.LastSeenAt = now;
                if (string.IsNullOrWhiteSpace(contact.Name) && !string.IsNullOrWhiteSpace(profileName))
                    contact.Name = profileName;
                contact.UpdatedAt = now;
            }

            return contact;
        }

        private async Task<(WhatsAppConversation conversation, bool isNew)> FindOrCreateConversationAsync(
            WhatsAppContact contact, WhatsAppAccount account, DateTime now, CancellationToken ct, bool applyAccountDefault = true)
        {
            var conversation = await _context.WhatsAppConversations
                .FirstOrDefaultAsync(c => c.ContactId == contact.Id && c.WhatsAppAccountId == account.Id, ct);

            var isNew = conversation == null;

            if (conversation == null)
            {
                conversation = new WhatsAppConversation
                {
                    Id = Guid.NewGuid(),
                    ContactId = contact.Id,
                    WhatsAppAccountId = account.Id,
                    // Resolve lead/handoff routing before applying the account's default.
                    AssignedSalesAgentId = applyAccountDefault
                        ? await ChatAssignmentPolicy.ActiveAgentAsync(_context, account.AssignedSalesAgentId, ct) : null,
                    Status = (byte)ConversationStatus.New,
                    LeadStage = (byte)LeadStage.New,
                    UnreadCount = 0,
                    OpenedAt = now,
                    CreatedAt = now
                };
                _context.WhatsAppConversations.Add(conversation);
            }
            else if (conversation.Status == (byte)ConversationStatus.Closed || conversation.Status == (byte)ConversationStatus.WaitingForCustomer)
            {
                conversation.Status = (byte)ConversationStatus.Open;
            }

            conversation.AssignedSalesAgentId = await ChatAssignmentPolicy.ActiveAgentAsync(
                _context, conversation.AssignedSalesAgentId, ct);
            return (conversation, isNew);
        }

        /// <summary>
        /// A message the salesperson sent from the WhatsApp Business mobile app itself
        /// (not through our inbox). Persist only — never resend through Cloud API, and
        /// never bump UnreadCount since this isn't something the CRM needs to flag.
        /// </summary>
        private async Task ProcessMessageEchoAsync(WhatsAppAccount account, JToken echoJ, CancellationToken ct)
        {
            try
            {
                var wamid = echoJ["id"]?.ToString();
                if (string.IsNullOrWhiteSpace(wamid))
                    return;

                var alreadyExists = await _context.WhatsAppMessages
                    .AsNoTracking()
                    .AnyAsync(m => m.WhatsAppMessageId == wamid, ct);
                if (alreadyExists)
                    return;

                var toWaId = echoJ["to"]?.ToString();
                if (string.IsNullOrWhiteSpace(toWaId))
                    return;

                var now = DateTime.UtcNow;

                if (_adminLearning != null && await _adminLearning.IsPrivateAsync(account.Id, toWaId, ct)) return;
                var contact = await FindOrCreateContactAsync(toWaId, null, now, ct);
                var (conversation, isNewConversation) = await FindOrCreateConversationAsync(contact, account, now, ct);
            await using var chatGate = await ConversationLock.AcquireAsync(_context, "conversation:" + conversation.Id, ct);
            if (!isNewConversation) await _context.Entry(conversation).ReloadAsync(ct);

                var (messageType, textBody, mediaId) = ExtractContent(echoJ);
                var whatsAppTimestamp = ParseUnixTimestamp(echoJ["timestamp"]?.ToString()) ?? now;

                var message = new WhatsAppMessage
                {
                    Id = Guid.NewGuid(),
                    ConversationId = conversation.Id,
                    WhatsAppAccountId = account.Id,
                    WhatsAppMessageId = wamid,
                    Direction = (byte)MessageDirection.Outgoing,
                    MessageType = (byte)messageType,
                    MessageSource = (byte)MessageSource.WhatsAppBusinessApp,
                    TextBody = textBody,
                    MediaId = mediaId,
                    Status = (byte)MessageStatus.Sent,
                    WhatsAppTimestamp = whatsAppTimestamp,
                    CreatedAt = now
                };
                _context.WhatsAppMessages.Add(message);

                await _controls.TakeOverLockedAsync(conversation, null, "Staff replied from the WhatsApp Business app.", ct);
                conversation.LastMessageAt = whatsAppTimestamp;
                conversation.UpdatedAt = now;
                if (conversation.Status == (byte)ConversationStatus.New)
                    conversation.Status = (byte)ConversationStatus.WaitingForCustomer;

                await _context.SaveChangesAsync(ct);

                if (isNewConversation)
                {
                    _context.AuditLogs.Add(new AuditLog
                    {
                        Id = Guid.NewGuid(),
                        ActorType = 2, // system (DB allows 1 = user, 2 = system)
                        EventType = "ConversationCreated",
                        EntityType = "WhatsAppConversation",
                        EntityId = conversation.Id,
                        CreatedAt = now
                    });
                    await _context.SaveChangesAsync(ct);
                }

                await _notifier.NewMessageAsync(message, conversation.AssignedSalesAgentId);
            }
            catch (Exception ex)
            {
                _logger.LogError("Error processing staff echo for account {AccountId} ({ErrorType})", account.Id, ex.GetType().Name);
                throw;
            }
        }

        /// <summary>
        /// One-time Coexistence chat-history sync. The public documentation for this payload
        /// shape is thinner than the regular messages/statuses fields, so this is deliberately
        /// defensive: it tries the documented "threads[].messages[]" shape, tolerates it being
        /// absent, and never lets an unexpected structure fail the surrounding webhook call.
        /// </summary>
        private async Task ProcessHistoryChunkAsync(WhatsAppAccount account, JToken historyChunk, CancellationToken ct)
        {
            try
            {
                var threadsJ = historyChunk["threads"] as JArray;
                if (threadsJ == null)
                {
                    _logger.LogInformation("Received a 'history' webhook chunk with no recognizable threads[] array for account {AccountId} — skipping.", account.Id);
                    return;
                }

                var now = DateTime.UtcNow;

                foreach (var thread in threadsJ)
                {
                    var threadContactId = thread["id"]?.ToString();
                    var messagesJ = thread["messages"] as JArray;
                    if (string.IsNullOrWhiteSpace(threadContactId) || messagesJ == null)
                        continue;

                    if (_adminLearning != null && await _adminLearning.IsPrivateAsync(account.Id, threadContactId, ct)) continue;

                    var contact = await FindOrCreateContactAsync(threadContactId, null, now, ct);
                    var (conversation, _) = await FindOrCreateConversationAsync(contact, account, now, ct);

                    foreach (var historyMessageJ in messagesJ)
                    {
                        var wamid = historyMessageJ["id"]?.ToString();
                        if (string.IsNullOrWhiteSpace(wamid))
                            continue;

                        var alreadyExists = await _context.WhatsAppMessages
                            .AsNoTracking()
                            .AnyAsync(m => m.WhatsAppMessageId == wamid, ct);
                        if (alreadyExists)
                            continue;

                        var fromWaId = historyMessageJ["from"]?.ToString();
                        var direction = string.Equals(fromWaId, threadContactId, StringComparison.OrdinalIgnoreCase)
                            ? MessageDirection.Incoming
                            : MessageDirection.Outgoing;

                        var (messageType, textBody, mediaId) = ExtractContent(historyMessageJ);
                        var whatsAppTimestamp = ParseUnixTimestamp(historyMessageJ["timestamp"]?.ToString()) ?? now;

                        _context.WhatsAppMessages.Add(new WhatsAppMessage
                        {
                            Id = Guid.NewGuid(),
                            ConversationId = conversation.Id,
                            WhatsAppAccountId = account.Id,
                            WhatsAppMessageId = wamid,
                            Direction = (byte)direction,
                            MessageType = (byte)messageType,
                            MessageSource = direction == MessageDirection.Incoming ? (byte)MessageSource.Customer : (byte)MessageSource.WhatsAppBusinessApp,
                            TextBody = textBody,
                            MediaId = mediaId,
                            Status = (byte)(direction == MessageDirection.Incoming ? MessageStatus.Received : MessageStatus.Sent),
                            WhatsAppTimestamp = whatsAppTimestamp,
                            CreatedAt = now
                        });

                        if (conversation.LastMessageAt == null || whatsAppTimestamp > conversation.LastMessageAt)
                            conversation.LastMessageAt = whatsAppTimestamp;
                    }

                    conversation.UpdatedAt = now;
                }

                await _context.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing a 'history' webhook chunk for account {AccountId}. Skipping this chunk.", account.Id);
            }
        }

        private async Task TryConnectHandoffAsync(WhatsAppConversation conversation, WhatsAppAccount account,
                                                  string fromWaId, string? textBody, DateTime now, CancellationToken ct)
        {
            if (conversation.LeadId != null)
                return;

            var match = string.IsNullOrWhiteSpace(textBody) ? Match.Empty : HandoffRefPattern.Match(textBody);
            if (!match.Success)
            {
                // No reference code (deleted by the customer, or they messaged the number directly)
                await TryLinkLeadByPhoneAsync(conversation, account, fromWaId, now, ct);
                return;
            }

            var referenceCode = match.Value;

            var handoff = await _context.WhatsAppHandoffs
                .FirstOrDefaultAsync(h => h.ReferenceCode == referenceCode &&
                    (h.Status == (byte)HandoffStatus.Generated || h.Status == (byte)HandoffStatus.Sent), ct);

            if (handoff == null)
            {
                await TryLinkLeadByPhoneAsync(conversation, account, fromWaId, now, ct);
                return;
            }

            conversation.LeadId = handoff.LeadId;
            // A reference sent before a transfer must never take the chat from its current owner.
            var leadOwner = await _context.Leads.Where(l => l.Id == handoff.LeadId)
                .Select(l => l.AssignedSalesId).SingleOrDefaultAsync(ct);
            var suggested = await ChatAssignmentPolicy.ResolveAsync(_context, leadOwner, handoff.AssignedSalesAgentId, ct);
            conversation.AssignedSalesAgentId = await ChatAssignmentPolicy.ResolveAsync(
                _context, conversation.AssignedSalesAgentId, suggested, ct);

            handoff.ConversationId = conversation.Id;
            handoff.Status = (byte)HandoffStatus.Connected;
            handoff.ConnectedAt = now;

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorType = 2, // system (DB allows 1 = user, 2 = system)
                EventType = "WhatsAppConnected",
                EntityType = "WhatsAppHandoff",
                EntityId = handoff.Id,
                NewValueJson = $"{{\"conversationId\":\"{conversation.Id}\",\"leadId\":\"{handoff.LeadId}\"}}",
                CreatedAt = now
            });
        }

        /// <summary>
        /// Fallback when there is no handoff reference: link the chat to the lead with the same
        /// phone number and hand it to that lead's salesperson. Lead phones are stored as entered
        /// (Egyptian local "01…" from the website form), WhatsApp sends international "201…".
        /// </summary>
        private async Task TryLinkLeadByPhoneAsync(WhatsAppConversation conversation, WhatsAppAccount account,
                                                   string fromWaId, DateTime now, CancellationToken ct)
        {
            var normalized = PhoneNumbers.Normalize(fromWaId);
            if (!PhoneNumbers.IsValid(normalized))
                return;

            var phones = PhoneNumbers.StoredVariants(normalized);

            var lead = await _context.Leads
                .AsNoTracking()
                .Where(l => phones.Contains(l.Phone))
                .Select(l => new { l.Id, l.AssignedSalesId })
                .FirstOrDefaultAsync(ct);

            if (lead == null)
                return;

            conversation.LeadId = lead.Id;

            conversation.AssignedSalesAgentId = await ChatAssignmentPolicy.ResolveAsync(
                _context, conversation.AssignedSalesAgentId, lead.AssignedSalesId, ct);

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorType = 2, // system (DB allows 1 = user, 2 = system)
                EventType = "WhatsAppLinkedByPhone",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                NewValueJson = $"{{\"leadId\":\"{lead.Id}\",\"assignedTo\":\"{conversation.AssignedSalesAgentId}\"}}",
                CreatedAt = now
            });
        }

        private async Task ProcessStatusUpdateAsync(JToken statusJ, CancellationToken ct, Guid accountId)
        {
            if (_adminLearning != null && await _adminLearning.StatusAsync(accountId, statusJ, ct)) return;
            var wamid = statusJ["id"]?.ToString();
            var statusStr = statusJ["status"]?.ToString();
            if (string.IsNullOrWhiteSpace(wamid) || string.IsNullOrWhiteSpace(statusStr))
                return;

            var newStatus = statusStr switch
            {
                "sent" => MessageStatus.Sent,
                "delivered" => MessageStatus.Delivered,
                "read" => MessageStatus.Read,
                "failed" => MessageStatus.Failed,
                _ => (MessageStatus?)null
            };
            if (newStatus == null)
                return;

            var message = await _context.WhatsAppMessages
                .FirstOrDefaultAsync(m => m.WhatsAppMessageId == wamid, ct);
            if (message == null)
                return; // status for a message we haven't recorded yet (or don't own) — safe to ignore

            // Idempotent / monotonic — never let a redelivered "delivered" event overwrite a later "read".
            if (message.Status >= (byte)newStatus && newStatus != MessageStatus.Failed)
                return;

            message.Status = (byte)newStatus;

            if (newStatus == MessageStatus.Failed)
            {
                var error = (statusJ["errors"] as JArray)?.FirstOrDefault();
                message.ErrorCode = error?["code"]?.ToString();
                message.ErrorMessage = error?["title"]?.ToString() ?? error?["message"]?.ToString();
            }

            await _context.SaveChangesAsync(ct);

            await _notifier.MessageStatusUpdatedAsync(message.Id, message.ConversationId, message.Status, message.ErrorMessage);

            if (newStatus == MessageStatus.Failed && message.ErrorCode == PhoneNumbers.NotOnWhatsAppErrorCode)
                await NotifyNotOnWhatsAppAsync(message.ConversationId, message.CreatedAt, ct);
        }

        // The customer's number can't get WhatsApp messages — tell their salesperson to call instead
        private async Task NotifyNotOnWhatsAppAsync(Guid conversationId, DateTime sentAt, CancellationToken ct)
        {
            try
            {
                var info = await _context.WhatsAppConversations.AsNoTracking()
                    .Where(c => c.Id == conversationId && c.Lead != null)
                    .Select(c => new
                    {
                        c.Lead!.Id, c.Lead.FullName, c.Lead.Phone, Agent = c.Lead.AssignedSalesId ?? c.AssignedSalesAgentId,
                        // Wrote to us before = they do have WhatsApp: blocked us, or switched it off
                        LastWrote = c.WhatsAppMessages.Where(m => m.Direction == (byte)MessageDirection.Incoming && m.WhatsAppTimestamp < sentAt)
                                                      .Max(m => (DateTime?)m.WhatsAppTimestamp)
                    })
                    .FirstOrDefaultAsync(ct);
                if (info?.Agent == null) return;

                // More than 24 hours after the client's last message only a ready-made message (template) can be sent
                var wasTemplate = info.LastWrote != null && info.LastWrote < sentAt.AddHours(-24);
                var title = info.LastWrote == null ? "عميل مش على واتساب — كلّمه تليفون"
                    : wasTemplate ? "الرسالة الجاهزة ما وصلتش للعميل (ممكن عمل بلوك أو قفل واتساب) — كلّمه تليفون"
                    : "واتساب ما وصّلش رسالتك للعميل (ممكن بلوك) — كلّمه تليفون";
                await _notifications.SendAsync(info.Agent.Value, title,
                    $"{info.FullName} — {info.Phone}", link: $"/TeleSales/LeadDetail/{info.Id}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send the not-on-WhatsApp notification for conversation {ConversationId}", conversationId);
            }
        }

        private static (WhatsAppMessageType type, string? textBody, string? mediaId) ExtractContent(JToken messageJ)
        {
            var type = messageJ["type"]?.ToString() ?? "unknown";

            return type switch
            {
                "text" => (WhatsAppMessageType.Text, messageJ["text"]?["body"]?.ToString(), null),
                "image" => (WhatsAppMessageType.Image, messageJ["image"]?["caption"]?.ToString(), messageJ["image"]?["id"]?.ToString()),
                "video" => (WhatsAppMessageType.Video, messageJ["video"]?["caption"]?.ToString(), messageJ["video"]?["id"]?.ToString()),
                "audio" => (WhatsAppMessageType.Audio, null, messageJ["audio"]?["id"]?.ToString()),
                "document" => (WhatsAppMessageType.Document, messageJ["document"]?["caption"]?.ToString() ?? messageJ["document"]?["filename"]?.ToString(), messageJ["document"]?["id"]?.ToString()),
                "sticker" => (WhatsAppMessageType.Sticker, null, messageJ["sticker"]?["id"]?.ToString()),
                "location" => (WhatsAppMessageType.Location, FormatLocation(messageJ["location"]), null),
                "contacts" => (WhatsAppMessageType.Contacts, "Contact card", null),
                "interactive" => (WhatsAppMessageType.Interactive, ExtractInteractiveText(messageJ["interactive"]), null),
                "button" => (WhatsAppMessageType.Interactive, messageJ["button"]?["text"]?.ToString(), null),
                "reaction" => (WhatsAppMessageType.Reaction, messageJ["reaction"]?["emoji"]?.ToString(), null),
                "system" => (WhatsAppMessageType.Text, messageJ["system"]?["body"]?.ToString() ?? "تنبيه من واتساب", null),
                "order" => (WhatsAppMessageType.Text, "🛒 العميل بعت طلب منتجات", null),
                // Never Unknown (0): the DB default would silently turn it into an empty text message
                _ => (WhatsAppMessageType.Unsupported, UnsupportedText(messageJ), null)
            };
        }

        /// <summary>What to show for a message the Cloud API doesn't deliver (Meta sends type "unsupported").</summary>
        internal static string UnsupportedText(JToken messageJ)
        {
            // Meta often sends the generic title "Unsupported message type" alongside a more useful
            // unsupported.type/details value, so inspect all descriptors instead of taking only the first.
            var descriptor = string.Join(" ", new[]
            {
                messageJ["errors"]?[0]?["title"]?.ToString(),
                messageJ["errors"]?[0]?["details"]?.ToString(),
                messageJ["errors"]?[0]?["error_data"]?["details"]?.ToString(),
                messageJ["unsupported"]?["type"]?.ToString(),
                messageJ["type"]?.ToString()
            }.Where(value => !string.IsNullOrWhiteSpace(value))).ToLowerInvariant();
            var kind = descriptor switch
            {
                var t when t.Contains("poll") => "استطلاع رأي",
                var t when t.Contains("view") || t.Contains("ephemeral") => "صورة/فيديو بيتشاف مرة واحدة",
                var t when t.Contains("edit") => "تعديل على رسالة",
                var t when t.Contains("event") => "دعوة لمناسبة",
                _ => null
            };
            return kind == null
                ? "⚠️ العميل بعت رسالة نوعها مش بيوصل عن طريق واتساب API — اطلب منه يكتبها نص"
                : $"⚠️ العميل بعت {kind} ودي مش بتوصل عن طريق واتساب API — اطلب منه يكتبها نص";
        }

        /// <summary>
        /// Preserve the useful part of Meta's unsupported-message envelope. The original content is
        /// not delivered by Cloud API, but these fields let support distinguish known/new API types.
        /// </summary>
        internal static bool ShouldRunCustomerAutomation(WhatsAppMessageType messageType) =>
            messageType != WhatsAppMessageType.Unsupported;

        internal static (string? errorCode, string? errorMessage) ExtractUnsupportedDiagnostics(JToken messageJ)
        {
            var error = (messageJ["errors"] as JArray)?.FirstOrDefault();
            var code = Limit(error?["code"]?.ToString(), 50);
            var title = error?["title"]?.ToString();
            var details = error?["details"]?.ToString() ?? error?["error_data"]?["details"]?.ToString();
            var unsupportedType = messageJ["unsupported"]?["type"]?.ToString();

            var parts = new[] { title, details, unsupportedType }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase);

            return (code, Limit(string.Join(" | ", parts), 500));
        }

        /// <summary>
        /// Meta attaches Click-to-WhatsApp attribution to the inbound message as a referral object.
        /// It is independent from message.type and must be saved even when the content is unsupported.
        /// </summary>
        internal static WhatsAppAdReferral? ExtractAdReferral(JToken messageJ)
        {
            var referral = messageJ["referral"];
            if (referral == null || referral.Type != JTokenType.Object) return null;

            var result = new WhatsAppAdReferral(
                Limit(referral["source_id"]?.ToString(), 100),
                Limit(referral["ctwa_clid"]?.ToString(), 1000),
                Limit(referral["source_type"]?.ToString(), 30),
                Limit(referral["source_url"]?.ToString(), 2000),
                Limit(referral["headline"]?.ToString(), 500),
                Limit(referral["body"]?.ToString(), 2000),
                Limit(referral["media_type"]?.ToString(), 30));

            return result.SourceId == null && result.ClickId == null && result.SourceUrl == null
                ? null
                : result;
        }

        private async Task ApplyReferralCampaignToLeadAsync(
            WhatsAppConversation conversation,
            Guid? referralCampaignId,
            WhatsAppAdReferral? referral,
            CancellationToken ct)
        {
            if (conversation.LeadId == null || referral == null) return;

            var lead = await _context.Leads.FirstOrDefaultAsync(l => l.Id == conversation.LeadId, ct);
            if (lead == null) return;
            lead.CampaignId ??= referralCampaignId;
            if (lead.AdCountry == null)
            {
                lead.AdText = Limit(referral.Headline + "\n" + referral.Body, 3000);
                lead.AdCountry = CountryRouting.Detect(lead.AdText);
            }
        }

        private static string? Limit(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            return value.Length <= maxLength ? value : value[..maxLength];
        }

        private static string? FormatLocation(JToken? location)
        {
            if (location == null) return null;
            var lat = location["latitude"]?.ToString();
            var lng = location["longitude"]?.ToString();
            var name = location["name"]?.ToString();
            return string.IsNullOrWhiteSpace(name) ? $"{lat},{lng}" : $"{name} ({lat},{lng})";
        }

        private static string? ExtractInteractiveText(JToken? interactive)
        {
            if (interactive == null) return null;
            return interactive["button_reply"]?["title"]?.ToString()
                ?? interactive["list_reply"]?["title"]?.ToString();
        }

        private static DateTime? ParseUnixTimestamp(string? seconds)
        {
            if (string.IsNullOrWhiteSpace(seconds) || !long.TryParse(seconds, out var s))
                return null;
            return DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime;
        }
    }
}
