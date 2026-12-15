using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.DTOs;
using RecruitmentSaaS.Models.Entities;
using RecruitmentSaaS.Services;
using System.Security.Claims;

namespace RecruitmentSaaS.Controllers.Api
{
    [Route("api/conversations")]
    [ApiController]
    [AutoValidateAntiforgeryToken]
    [Authorize(Roles = WhatsAppAuthorization.AllowedRoles)]
    public class ConversationsController : ControllerBase
    {
        private const int PageSize = 30;
        private const int MessagePageSize = 40;
        private const string BlockedContactError = "العميل محظور — فك الحظر قبل إرسال أي رسالة";

        private readonly RecruitmentCrmContext _context;
        private readonly IWhatsAppCloudApiService _cloudApi;
        private readonly IInboxRealtimeNotifier _notifier;
        private readonly WhatsAppMediaCache _mediaCache;
        private readonly INotificationService _notifications;
        private readonly IConfiguration _config;

        public ConversationsController(
            RecruitmentCrmContext context,
            IWhatsAppCloudApiService cloudApi,
            IInboxRealtimeNotifier notifier,
            IWebHostEnvironment env,
            IConfiguration config,
            INotificationService notifications)
        {
            _context = context;
            _cloudApi = cloudApi;
            _notifier = notifier;
            _notifications = notifications;
            _config = config;
            _mediaCache = WhatsAppMediaCache.For(env, config);
        }

        private Guid CurrentUserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        private string CurrentUserName => User.FindFirstValue(ClaimTypes.Name) ?? "مستخدم";
        private string? CurrentRole => User.FindFirstValue(ClaimTypes.Role);
        private bool IsOrgWide => WhatsAppAuthorization.IsOrgWide(CurrentRole);

        // Whose chats I may see, loaded once per request
        private WhatsAppVisibility? _visibility;
        private async Task<WhatsAppVisibility> VisibilityAsync() =>
            _visibility ??= await WhatsAppScope.ForUserAsync(_context, CurrentRole, CurrentUserId);

        private async Task<bool> CanSeeAsync(WhatsAppConversation c)
        {
            var leadTeam = c.LeadId == null ? null : await _context.Leads.Where(l => l.Id == c.LeadId).Select(l => l.TeamManagerId).SingleOrDefaultAsync();
            var visible = WhatsAppScope.CanSee(await VisibilityAsync(), c.AssignedSalesAgentId, c.PendingTeamManagerId, c.WhatsAppAccountId, c.AssignedAiSalesAgentId, leadTeam);
            _deniedBecauseAi = !visible && WhatsAppScope.IsHeldByAi(c.AssignedSalesAgentId, c.AssignedAiSalesAgentId);
            return visible;
        }

        // Set when the last CanSeeAsync refused a chat because the AI holds it, so the reply can say so.
        private bool _deniedBecauseAi;
        private IActionResult Denied() => _deniedBecauseAi
            ? StatusCode(403, new { error = WhatsAppScope.HeldByAiMessage, heldByAi = true })
            : Forbid();

        // May a chat be given to this person? (the TeleSales manager: only their team)
        private async Task<bool> CanSeeAgentAsync(Guid agentId) =>
            WhatsAppScope.CanSee((await VisibilityAsync()).Agents, agentId);

        // ── GET /api/conversations ────────────────────────────────────────────
        // accountId=<guid|all>  assigned=<me|unassigned|<agentGuid>>  team=<managerGuid>  status=<byte>
        // unreadOnly=<bool>  search=<text>  page=<int>
        [HttpGet]
        public async Task<IActionResult> List(
            [FromQuery] Guid? accountId,
            [FromQuery] string? assigned,
            [FromQuery] Guid? team,
            [FromQuery] byte? status,
            [FromQuery] bool unreadOnly = false,
            [FromQuery] string? outcome = null,
            [FromQuery] string? search = null,
            [FromQuery] bool blockedOnly = false,
            [FromQuery] int page = 1,
            [FromQuery] int? pageSize = null,
            [FromQuery] string? country = null)
        {
            // The list grows as you scroll: the page asks for everything it has shown so far (up to 1000)
            var size = Math.Clamp(pageSize ?? PageSize, 1, 1000);
            var userId = CurrentUserId;

            var query = _context.WhatsAppConversations.AsNoTracking().AsQueryable();

            query = query.ApplyVisibility(await VisibilityAsync());
            query = blockedOnly ? query.Where(c => c.Contact.IsBlocked) : query.Where(c => !c.Contact.IsBlocked);

            if (accountId.HasValue)
                query = query.Where(c => c.WhatsAppAccountId == accountId.Value);

            if (!string.IsNullOrEmpty(country))
            {
                if (country != "unknown" && !CountryRouting.Countries.Contains(country))
                    return BadRequest(new { error = "الدولة غير صحيحة" });
                query = CountryRouting.FilterInboxCountry(query, country == "unknown" ? null : country);
            }

            if (status.HasValue)
                query = query.Where(c => c.Status == status.Value);

            if (unreadOnly)
                query = query.Where(c => c.UnreadCount > 0);

            // The "حالة العميل" filters — same order of precedence as CustomerOutcomeService.Current
            switch (outcome)
            {
                case CustomerOutcomeService.Lost:
                    query = query.Where(c => c.LeadStage == (byte)LeadStage.Lost || (c.Lead != null && c.Lead.Status == 8));
                    break;
                case CustomerOutcomeService.InTurkey:
                    query = query.Where(c => c.LeadStage != (byte)LeadStage.Lost && c.Lead != null && c.Lead.Status == 9);
                    break;
                case CustomerOutcomeService.Visited:
                    query = query.Where(c => c.LeadStage != (byte)LeadStage.Lost && c.Lead != null && (c.Lead.Status == 6 || c.Lead.Status == 7));
                    break;
                case CustomerOutcomeService.Booked:
                    query = query.Where(c => c.LeadStage != (byte)LeadStage.Lost && c.Lead != null && c.Lead.Status == 5);
                    break;
                case CustomerOutcomeService.FollowUp:
                    query = query.Where(c => c.Status == (byte)ConversationStatus.FollowUp && c.LeadStage != (byte)LeadStage.Lost
                                          && (c.Lead == null || c.Lead.Status < 5));
                    break;
                case CustomerOutcomeService.Waiting:
                    query = query.Where(c => c.Status == (byte)ConversationStatus.WaitingForCustomer && c.LeadStage != (byte)LeadStage.Lost
                                          && (c.Lead == null || c.Lead.Status < 5));
                    break;
            }

            if (!string.IsNullOrWhiteSpace(assigned))
            {
                if (assigned == "me")
                    query = query.Where(c => c.AssignedSalesAgentId == userId);
                else if (assigned == "unassigned")
                    query = query.Where(c => c.AssignedSalesAgentId == null && c.AssignedAiSalesAgentId == null);
                else if (assigned == "ai")
                    query = query.Where(c => c.AssignedAiSalesAgentId != null); // every chat the AI sales assistant handles
                else if (Guid.TryParse(assigned, out var agentId))
                    query = query.Where(c => c.AssignedSalesAgentId == agentId);
            }

            // All chats of one TeleSales team (agents whose manager is <team>)
            if (team.HasValue)
                query = query.Where(c => c.AssignedSalesAgent != null && (c.AssignedSalesAgent.ManagerId == team.Value || c.AssignedSalesAgent.TeamMemberships.Any(m => m.ManagerId == team.Value)));

            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                query = query.Where(c =>
                    (c.Contact.Name != null && c.Contact.Name.Contains(s)) ||
                    c.Contact.WhatsAppPhoneNumber.Contains(s) ||
                    (c.Lead != null && c.Lead.LeadCode != null && c.Lead.LeadCode.Contains(s)));
            }

            var totalCount = await query.CountAsync();

            var items = await query
                .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
                .Skip((Math.Max(page, 1) - 1) * size)
                .Take(size)
                .Select(c => new ConversationListItemDto
                {
                    Id = c.Id,
                    ContactName = c.Contact.Name ?? c.Contact.WhatsAppPhoneNumber,
                    ContactPhone = c.Contact.WhatsAppPhoneNumber,
                    WhatsAppAccountId = c.WhatsAppAccountId,
                    WhatsAppAccountName = c.WhatsAppAccount.Name,
                    AssignedSalesAgentId = c.AssignedSalesAgentId,
                    AssignedAiSalesAgentId = c.AssignedAiSalesAgentId,
                    AssignedSalesAgentName = c.AssignedSalesAgent != null ? c.AssignedSalesAgent.FullName : null,
                    IsBlocked = c.Contact.IsBlocked,
                    Status = c.Status,
                    LeadStage = c.LeadStage,
                    UnreadCount = c.UnreadCount,
                    LastMessageAt = c.LastMessageAt,
                    LeadCode = c.Lead != null ? c.Lead.LeadCode : null,
                    AdCountry = c.Lead != null && c.Lead.AdCountry != null ? c.Lead.AdCountry : c.AdCountry,
                    RoutedCountry = c.Lead != null ? c.Lead.RoutedCountry : null,
                    IntakeStatus = c.IntakeStatus,
                    LastMessagePreview = _context.WhatsAppMessages
                        .Where(m => m.ConversationId == c.Id)
                        .OrderByDescending(m => m.CreatedAt)
                        .Select(m => m.TextBody)
                        .FirstOrDefault(),
                    LastMessageDirection = _context.WhatsAppMessages
                        .Where(m => m.ConversationId == c.Id)
                        .OrderByDescending(m => m.CreatedAt)
                        .Select(m => (byte?)m.Direction)
                        .FirstOrDefault(),
                    LastMessageStatus = _context.WhatsAppMessages
                        .Where(m => m.ConversationId == c.Id)
                        .OrderByDescending(m => m.CreatedAt)
                        .Select(m => (byte?)m.Status)
                        .FirstOrDefault(),
                    LastMessageType = _context.WhatsAppMessages
                        .Where(m => m.ConversationId == c.Id)
                        .OrderByDescending(m => m.CreatedAt)
                        .Select(m => (byte?)m.MessageType)
                        .FirstOrDefault()
                })
                .ToListAsync();

            return Ok(new { items, totalCount, page, pageSize = size });
        }

        // ── GET /api/conversations/{id} ───────────────────────────────────────
        [HttpGet("{id:guid}")]
        public async Task<IActionResult> Get(Guid id)
        {
            var conversation = await _context.WhatsAppConversations
                .AsNoTracking()
                .Include(c => c.Contact)
                .Include(c => c.WhatsAppAccount)
                .Include(c => c.AssignedSalesAgent)
                .Include(c => c.Lead)
                .FirstOrDefaultAsync(c => c.Id == id);

            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var dto = new ConversationDetailDto
            {
                Id = conversation.Id,
                ContactName = conversation.Contact.Name ?? conversation.Contact.WhatsAppPhoneNumber,
                ContactPhone = conversation.Contact.WhatsAppPhoneNumber,
                WhatsAppAccountId = conversation.WhatsAppAccountId,
                WhatsAppAccountName = conversation.WhatsAppAccount.Name,
                AssignedSalesAgentId = conversation.AssignedSalesAgentId,
                AssignedAiSalesAgentId = conversation.AssignedAiSalesAgentId,
                AssignedSalesAgentName = conversation.AssignedSalesAgent?.FullName,
                IsBlocked = conversation.Contact.IsBlocked,
                Status = conversation.Status,
                LeadStage = conversation.LeadStage,
                LostReason = conversation.LostReason,
                UnreadCount = conversation.UnreadCount,
                LastMessageAt = conversation.LastMessageAt,
                LeadId = conversation.LeadId,
                LeadFullName = conversation.Lead?.FullName,
                LeadCode = conversation.Lead?.LeadCode,
                Age = conversation.Lead?.Age ?? conversation.IntakeAge,
                Job = !string.IsNullOrWhiteSpace(conversation.Lead?.InterestedJobTitle) ? conversation.Lead!.InterestedJobTitle : conversation.IntakeJob,
                CreatedAt = conversation.CreatedAt,
                OpenedAt = conversation.OpenedAt,
                IntakeStatus = conversation.IntakeStatus,
                IntakeName = conversation.IntakeName,
                IntakeAge = conversation.IntakeAge,
                IntakeJob = conversation.IntakeJob,
                IntakeHandoffReason = conversation.IntakeHandoffReason
            };
            // Use the message's receiving account: the current chat/account may have changed
            // and outbound templates do not mean the customer has contacted that number.
            var firstContact = await _context.WhatsAppMessages.AsNoTracking()
                .Where(m => m.Conversation.ContactId == conversation.ContactId
                    && m.Direction == (byte)MessageDirection.Incoming)
                .OrderBy(m => m.WhatsAppTimestamp)
                .ThenBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Select(m => new { m.WhatsAppAccount.Name, m.WhatsAppAccount.DisplayPhoneNumber })
                .FirstOrDefaultAsync();
            dto.FirstContactAccountName = firstContact?.Name;
            dto.FirstContactPhoneNumber = firstContact?.DisplayPhoneNumber;

            var windowCloses = await WindowClosesAtAsync(conversation.Id);
            dto.CanSendFreeText = windowCloses != null;
            dto.WindowClosesAt = windowCloses;

            dto.Outcome = CustomerOutcomeService.Current(conversation, conversation.Lead);
            dto.AppointmentAt = conversation.Lead?.AppointmentDate?.ToString("yyyy-MM-dd'T'HH:mm");
            dto.NextFollowUpAt = await _context.ConversationFollowUps.AsNoTracking()
                .Where(f => f.ConversationId == id && f.Status == (byte)FollowUpStatus.Pending)
                .OrderBy(f => f.DueAt).Select(f => (DateTime?)f.DueAt).FirstOrDefaultAsync();

            var referral = await _context.WhatsAppMessages.AsNoTracking()
                .Where(m => m.ConversationId == id && m.ReferralSourceId != null)
                .OrderByDescending(m => m.WhatsAppTimestamp)
                .Select(m => new
                {
                    m.ReferralSourceId,
                    m.ReferralClickId,
                    m.ReferralHeadline,
                    m.ReferralBody,
                    m.ReferralSourceUrl,
                    m.ReferralCampaignId,
                    CampaignName = m.ReferralCampaign != null ? m.ReferralCampaign.Name : null
                })
                .FirstOrDefaultAsync();
            dto.AdCountry = conversation.Lead?.AdCountry ?? conversation.AdCountry ?? CountryRouting.Detect(referral == null ? null : referral.ReferralHeadline + "\n" + referral.ReferralBody);
            dto.RoutedCountry = conversation.Lead?.RoutedCountry;
            if (referral != null)
            {
                dto.ReferralSourceId = referral.ReferralSourceId;
                dto.ReferralClickId = referral.ReferralClickId;
                dto.ReferralHeadline = referral.ReferralHeadline;
                dto.ReferralBody = referral.ReferralBody;
                dto.ReferralSourceUrl = referral.ReferralSourceUrl;
                dto.ReferralCampaignId = referral.ReferralCampaignId;
                dto.ReferralCampaignName = referral.CampaignName;
            }

            return Ok(dto);
        }

        // ── GET /api/conversations/{id}/messages?before=<iso-timestamp> ──────
        // Most recent page first; pass `before` (the oldest CreatedAt currently
        // loaded) to page further back in history as the user scrolls up.
        [HttpGet("{id:guid}/messages")]
        public async Task<IActionResult> Messages(Guid id, [FromQuery] DateTime? before)
        {
            var conversation = await _context.WhatsAppConversations
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var query = _context.WhatsAppMessages.AsNoTracking().Where(m => m.ConversationId == id);
            if (before.HasValue)
            {
                // The browser sends UTC ("…Z"); compare as the plain UTC value the DB stores
                var beforeUtc = DateTime.SpecifyKind(before.Value.Kind == DateTimeKind.Local ? before.Value.ToUniversalTime() : before.Value, DateTimeKind.Unspecified);
                query = query.Where(m => m.CreatedAt < beforeUtc);
            }

            var messages = await query
                .OrderByDescending(m => m.CreatedAt)
                .Take(MessagePageSize)
                .Select(m => new WhatsAppMessageDto
                {
                    Id = m.Id,
                    Direction = m.Direction,
                    MessageType = m.MessageType,
                    TextBody = m.TextBody,
                    MediaUrl = m.MediaUrl,
                    HasMedia = m.MediaId != null,
                    Status = m.Status,
                    ErrorMessage = m.ErrorMessage,
                    SenderUserId = m.SenderUserId,
                    SenderAiSalesAgentId = m.SenderAiSalesAgentId,
                    SenderUserName = m.SenderAiSalesAgentId != null ? "المساعد الافتراضي" : m.SenderUser != null ? m.SenderUser.FullName : (m.MessageSource == (byte)MessageSource.System ? "🤖 تلقائي" : null),
                    ReplyToMessageId = m.ReplyToMessageId,
                    WhatsAppTimestamp = m.WhatsAppTimestamp
                })
                .ToListAsync();

            messages.Reverse(); // oldest -> newest for rendering

            return Ok(new { messages, hasMore = messages.Count == MessagePageSize });
        }

        // ── POST /api/conversations/{id}/messages ─────────────────────────────
        // ── GET /api/conversations/{id}/messages/{messageId}/media ───────────
        // Streams a message's photo / voice note / file. Meta's media URLs need our access token,
        // so the browser can't load them directly.
        [HttpGet("{id:guid}/messages/{messageId:guid}/media")]
        public async Task<IActionResult> GetMedia(Guid id, Guid messageId, CancellationToken ct)
        {
            var conversation = await _context.WhatsAppConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var mediaId = await _context.WhatsAppMessages.AsNoTracking()
                .Where(m => m.Id == messageId && m.ConversationId == id)
                .Select(m => m.MediaId)
                .FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(mediaId)) return NotFound();

            // From the server's own copy when we have one; otherwise from Meta, then keep a copy
            var file = await _mediaCache.TryGetAsync(mediaId, ct);
            if (file == null)
            {
                file = await _cloudApi.DownloadMediaAsync(mediaId, ct);
                if (file == null) return NotFound(new { error = "تعذر تحميل الملف من واتساب (قد يكون انتهت صلاحيته)" });
                await _mediaCache.SaveAsync(mediaId, file, ct);
            }

            Response.Headers.CacheControl = "private, max-age=86400";
            return File(file.Data, file.ContentType, enableRangeProcessing: true); // range = seekable audio/video
        }

        // What WhatsApp accepts (https://developers.facebook.com/docs/whatsapp/cloud-api/reference/media)
        private static readonly Dictionary<string, (string type, long maxBytes)> AllowedMedia = new(StringComparer.OrdinalIgnoreCase)
        {
            ["image/jpeg"] = ("image", 5 * 1024 * 1024),
            ["image/png"] = ("image", 5 * 1024 * 1024),
            ["audio/ogg"] = ("audio", 16 * 1024 * 1024),
            ["audio/mp4"] = ("audio", 16 * 1024 * 1024),
            ["audio/aac"] = ("audio", 16 * 1024 * 1024),
            ["audio/mpeg"] = ("audio", 16 * 1024 * 1024),
            ["audio/amr"] = ("audio", 16 * 1024 * 1024),
            ["video/mp4"] = ("video", 16 * 1024 * 1024),
            ["video/3gpp"] = ("video", 16 * 1024 * 1024),
            ["application/pdf"] = ("document", 16 * 1024 * 1024),
            ["application/msword"] = ("document", 16 * 1024 * 1024),
            ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ("document", 16 * 1024 * 1024),
            ["application/vnd.ms-excel"] = ("document", 16 * 1024 * 1024),
            ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ("document", 16 * 1024 * 1024),
            ["text/plain"] = ("document", 16 * 1024 * 1024),
        };

        private static bool IsSmallJson(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 16_000) return false;
            try { using var _ = System.Text.Json.JsonDocument.Parse(value); return true; }
            catch (System.Text.Json.JsonException) { return false; }
        }

        // ── POST /api/conversations/{id}/media ────────────────────────────────
        // multipart: file, caption? — photo, voice note (audio/ogg opus), video or document
        [HttpPost("{id:guid}/media")]
        [RequestSizeLimit(20 * 1024 * 1024)]
        public async Task<IActionResult> SendMedia(Guid id, IFormFile? file, [FromForm] string? caption, [FromForm] string? recordingInfo, CancellationToken ct)
        {
            if (file == null || file.Length == 0) return BadRequest(new { error = "لم يتم اختيار ملف" });

            var mime = (file.ContentType ?? "").Split(';')[0].Trim();
            if (!AllowedMedia.TryGetValue(mime, out var kind))
                return BadRequest(new { error = $"نوع الملف غير مدعوم في واتساب ({mime})" });
            if (file.Length > kind.maxBytes)
                return BadRequest(new { error = $"حجم الملف أكبر من المسموح ({kind.maxBytes / (1024 * 1024)} ميجا)" });

            var conversation = await _context.WhatsAppConversations
                .Include(c => c.Contact)
                .Include(c => c.WhatsAppAccount)
                .FirstOrDefaultAsync(c => c.Id == id, ct);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();
            if (conversation.Contact.IsBlocked) return BadRequest(new { error = BlockedContactError });
            if (await WindowClosesAtAsync(conversation.Id) == null)
                return BadRequest(new { error = WindowClosedError });

            if (conversation.IntakeStatus == (byte)IntakeStatus.Collecting)
                conversation.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;   // a person took over from the AI assistant
            caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
            var fileName = Path.GetFileName(file.FileName);
            var now = DateTime.UtcNow;

            var message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversation.Id,
                WhatsAppAccountId = conversation.WhatsAppAccountId,
                Direction = (byte)MessageDirection.Outgoing,
                MessageType = (byte)(kind.type switch
                {
                    "image" => WhatsAppMessageType.Image,
                    "audio" => WhatsAppMessageType.Audio,
                    "video" => WhatsAppMessageType.Video,
                    _ => WhatsAppMessageType.Document
                }),
                MessageSource = (byte)MessageSource.CloudApi,
                TextBody = kind.type == "document" ? (caption ?? fileName) : caption,
                SenderUserId = CurrentUserId,
                Status = (byte)MessageStatus.Queued,
                WhatsAppTimestamp = now,
                CreatedAt = now
            };
            _context.WhatsAppMessages.Add(message);

            conversation.LastMessageAt = now;
            conversation.UpdatedAt = now;
            if (conversation.Status == (byte)ConversationStatus.New || conversation.Status == (byte)ConversationStatus.Open)
                conversation.Status = (byte)ConversationStatus.WaitingForCustomer;
            await _context.SaveChangesAsync(ct);

            byte[] data;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms, ct);
                data = ms.ToArray();
            }

            var phoneNumberId = conversation.WhatsAppAccount.PhoneNumberId;
            var upload = await _cloudApi.UploadMediaAsync(phoneNumberId, data, mime, string.IsNullOrWhiteSpace(fileName) ? "file" : fileName, ct);
            var result = upload.Success && upload.MediaId != null
                ? await _cloudApi.SendMediaMessageAsync(phoneNumberId, conversation.Contact.WhatsAppPhoneNumber, kind.type, upload.MediaId, caption, fileName, ct)
                : upload;

            message.MediaId = upload.MediaId; // lets us show our own sent photo / voice note back in the chat
            if (upload.MediaId != null) // we already have the bytes — no need to fetch our own file back from Meta later
                await _mediaCache.SaveAsync(upload.MediaId, new WhatsAppMediaFile { Data = data, ContentType = mime }, ct);
            message.Status = result.Success ? (byte)MessageStatus.Sent : (byte)MessageStatus.Failed;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.ErrorCode = result.ErrorCode;
            message.ErrorMessage = result.ErrorMessage;

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "MediaSent",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                NewValueJson = $"{{\"type\":\"{kind.type}\",\"mime\":\"{mime}\",\"bytes\":{file.Length}}}",
                CreatedAt = now
            });
            // Voice note recorder diagnostics from the browser (device, mic, recorder used, interruptions),
            // kept to trace notes that arrive cut up. Query: AuditLogs where EventType = 'VoiceNoteRecorded'.
            if (kind.type == "audio" && IsSmallJson(recordingInfo))
            {
                _context.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    ActorId = CurrentUserId,
                    ActorType = 1,
                    EventType = "VoiceNoteRecorded",
                    EntityType = "WhatsAppMessage",
                    EntityId = message.Id,
                    NewValueJson = recordingInfo,
                    Ipaddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                    CreatedAt = now
                });
            }
            await _context.SaveChangesAsync(ct);

            await _notifier.NewMessageAsync(message, conversation.AssignedSalesAgentId, CurrentUserName);
            if (!result.Success)
                await _notifier.MessageStatusUpdatedAsync(message.Id, conversation.Id, message.Status, message.ErrorMessage);

            return Ok(new WhatsAppMessageDto
            {
                Id = message.Id,
                Direction = message.Direction,
                MessageType = message.MessageType,
                TextBody = message.TextBody,
                HasMedia = message.MediaId != null,
                Status = message.Status,
                ErrorMessage = message.ErrorMessage,
                SenderUserId = message.SenderUserId,
                SenderUserName = CurrentUserName,
                WhatsAppTimestamp = message.WhatsAppTimestamp
            });
        }

        private const string WindowClosedError = "العميل لسه ما ردش — واتساب مش هيسمح بالرسائل العادية لحد ما يرد";

        // WhatsApp's customer-service window: free-form messages are allowed for 24 hours after the
        // customer's last message. Returns when it closes, or null if it's closed (or never opened).
        private async Task<DateTime?> WindowClosesAtAsync(Guid conversationId)
        {
            var lastIncoming = await _context.WhatsAppMessages
                .Where(m => m.ConversationId == conversationId && m.Direction == (byte)MessageDirection.Incoming)
                .MaxAsync(m => (DateTime?)m.WhatsAppTimestamp);
            if (lastIncoming == null) return null;
            var closes = lastIncoming.Value.AddHours(24);
            return closes > DateTime.UtcNow ? closes : null;
        }

        // ── POST /api/conversations/{id}/forward ──────────────────────────────
        // Re-sends a message from one chat into this one: text as text, photos / voice notes /
        // videos / files re-uploaded from our copy. Free-form messages are only allowed while the
        // customer's 24-hour window is open (they wrote to us in the last 24 hours).
        [HttpPost("{id:guid}/forward")]
        public async Task<IActionResult> Forward(Guid id, [FromBody] ForwardMessageDto dto, CancellationToken ct)
        {
            var target = await _context.WhatsAppConversations
                .Include(c => c.Contact)
                .Include(c => c.WhatsAppAccount)
                .FirstOrDefaultAsync(c => c.Id == id, ct);
            var source = await _context.WhatsAppConversations.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == dto.SourceConversationId, ct);
            if (target == null || source == null) return NotFound(new { error = "المحادثة غير موجودة" });
            if (!await CanSeeAsync(target) || !await CanSeeAsync(source))
                return Denied();
            if (target.Contact.IsBlocked) return BadRequest(new { error = BlockedContactError });

            var original = await _context.WhatsAppMessages.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == dto.MessageId && m.ConversationId == source.Id, ct);
            if (original == null) return NotFound(new { error = "الرسالة غير موجودة" });

            var now = DateTime.UtcNow;
            var lastIncoming = await _context.WhatsAppMessages
                .Where(m => m.ConversationId == target.Id && m.Direction == (byte)MessageDirection.Incoming)
                .MaxAsync(m => (DateTime?)m.WhatsAppTimestamp, ct);
            if (lastIncoming == null || lastIncoming < now.AddHours(-24))
                return BadRequest(new { error = "مينفعش تبعت للعميل ده دلوقتي — آخر رسالة منه أقدم من 24 ساعة، وواتساب بيسمح بس برسالة البداية المعتمدة" });

            if (target.IntakeStatus == (byte)IntakeStatus.Collecting)
                target.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;   // a person took over from the AI assistant
            var type = (WhatsAppMessageType)original.MessageType;
            var isMedia = type is WhatsAppMessageType.Image or WhatsAppMessageType.Audio or WhatsAppMessageType.Video or WhatsAppMessageType.Document;
            if (!isMedia && string.IsNullOrWhiteSpace(original.TextBody))
                return BadRequest(new { error = "نوع الرسالة دي مينفعش يتحوّل" });

            // Media: our server copy, else Meta's (received files stay downloadable for a while)
            WhatsAppMediaFile? file = null;
            string mime = "", kindType = "";
            if (isMedia)
            {
                if (string.IsNullOrWhiteSpace(original.MediaId)) return BadRequest(new { error = "الملف مش متاح للتحويل" });
                file = await _mediaCache.TryGetAsync(original.MediaId, ct) ?? await _cloudApi.DownloadMediaAsync(original.MediaId, ct);
                if (file == null) return BadRequest(new { error = "تعذر تحميل الملف (يمكن انتهت صلاحيته عند واتساب)" });
                mime = (file.ContentType ?? "").Split(';')[0].Trim();
                if (!AllowedMedia.TryGetValue(mime, out var kind))
                    return BadRequest(new { error = $"نوع الملف ده مينفعش يتبعت على واتساب ({mime})" });
                if (file.Data.Length > kind.maxBytes)
                    return BadRequest(new { error = "حجم الملف أكبر من المسموح" });
                kindType = kind.type;
            }

            var caption = isMedia && (kindType == "image" || kindType == "video") ? original.TextBody : null;
            var fileName = kindType == "document" ? (original.TextBody ?? "file") : null;

            var message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = target.Id,
                WhatsAppAccountId = target.WhatsAppAccountId,
                Direction = (byte)MessageDirection.Outgoing,
                MessageType = isMedia ? original.MessageType : (byte)WhatsAppMessageType.Text,
                MessageSource = (byte)MessageSource.CloudApi,
                TextBody = isMedia ? (kindType == "document" ? fileName : caption) : original.TextBody,
                SenderUserId = CurrentUserId,
                Status = (byte)MessageStatus.Queued,
                WhatsAppTimestamp = now,
                CreatedAt = now
            };
            _context.WhatsAppMessages.Add(message);
            target.LastMessageAt = now;
            target.UpdatedAt = now;
            if (target.Status == (byte)ConversationStatus.New || target.Status == (byte)ConversationStatus.Open)
                target.Status = (byte)ConversationStatus.WaitingForCustomer;
            await _context.SaveChangesAsync(ct);

            var phoneNumberId = target.WhatsAppAccount.PhoneNumberId;
            var to = target.Contact.WhatsAppPhoneNumber;
            WhatsAppSendResult result;
            if (isMedia)
            {
                var upload = await _cloudApi.UploadMediaAsync(phoneNumberId, file!.Data, mime, fileName ?? "file", ct);
                result = upload.Success && upload.MediaId != null
                    ? await _cloudApi.SendMediaMessageAsync(phoneNumberId, to, kindType, upload.MediaId, caption, fileName, ct)
                    : upload;
                message.MediaId = upload.MediaId;
                if (upload.MediaId != null)
                    await _mediaCache.SaveAsync(upload.MediaId, new WhatsAppMediaFile { Data = file.Data, ContentType = mime }, ct);
            }
            else
            {
                result = await _cloudApi.SendTextMessageAsync(phoneNumberId, to, original.TextBody!, ct);
            }

            message.Status = result.Success ? (byte)MessageStatus.Sent : (byte)MessageStatus.Failed;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.ErrorCode = result.ErrorCode;
            message.ErrorMessage = result.ErrorMessage;
            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "MessageForwarded",
                EntityType = "WhatsAppConversation",
                EntityId = target.Id,
                NewValueJson = $"{{\"fromConversation\":\"{source.Id}\",\"fromMessage\":\"{original.Id}\"}}",
                CreatedAt = now
            });
            await _context.SaveChangesAsync(ct);

            await _notifier.NewMessageAsync(message, target.AssignedSalesAgentId, CurrentUserName);
            if (!result.Success)
                return BadRequest(new { error = "تعذر التحويل" + (string.IsNullOrWhiteSpace(result.ErrorMessage) ? "" : ": " + result.ErrorMessage) });

            return Ok(new { success = true, conversationId = target.Id });
        }

        [HttpPost("{id:guid}/messages")]
        public async Task<IActionResult> SendMessage(Guid id, [FromBody] SendMessageDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var conversation = await _context.WhatsAppConversations
                .Include(c => c.Contact)
                .Include(c => c.WhatsAppAccount)
                .FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();
            if (conversation.Contact.IsBlocked) return BadRequest(new { error = BlockedContactError });
            if (await WindowClosesAtAsync(conversation.Id) == null)
                return BadRequest(new { error = WindowClosedError });

            if (conversation.IntakeStatus == (byte)IntakeStatus.Collecting)
                conversation.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;   // a person took over from the AI assistant
            var now = DateTime.UtcNow;

            var message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversation.Id,
                WhatsAppAccountId = conversation.WhatsAppAccountId,
                Direction = (byte)MessageDirection.Outgoing,
                MessageType = (byte)WhatsAppMessageType.Text,
                MessageSource = (byte)MessageSource.CloudApi,
                TextBody = dto.Text,
                SenderUserId = CurrentUserId,
                Status = (byte)MessageStatus.Queued,
                WhatsAppTimestamp = now,
                CreatedAt = now
            };
            _context.WhatsAppMessages.Add(message);

            var isFirstAgentReply = !await _context.WhatsAppMessages
                .AnyAsync(m => m.ConversationId == conversation.Id && m.Direction == (byte)MessageDirection.Outgoing);

            conversation.LastMessageAt = now;
            conversation.UpdatedAt = now;
            if (conversation.Status == (byte)ConversationStatus.New || conversation.Status == (byte)ConversationStatus.Open)
                conversation.Status = (byte)ConversationStatus.WaitingForCustomer;

            await _context.SaveChangesAsync();

            var result = await _cloudApi.SendTextMessageAsync(
                conversation.WhatsAppAccount.PhoneNumberId,
                conversation.Contact.WhatsAppPhoneNumber,
                dto.Text);

            message.Status = result.Success ? (byte)MessageStatus.Sent : (byte)MessageStatus.Failed;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.ErrorCode = result.ErrorCode;
            message.ErrorMessage = result.ErrorMessage;
            await _context.SaveChangesAsync();

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "MessageSent",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                CreatedAt = now
            });
            await _context.SaveChangesAsync();

            await _notifier.NewMessageAsync(message, conversation.AssignedSalesAgentId, CurrentUserName);
            if (!result.Success)
                await _notifier.MessageStatusUpdatedAsync(message.Id, conversation.Id, message.Status, message.ErrorMessage);

            return Ok(new WhatsAppMessageDto
            {
                Id = message.Id,
                Direction = message.Direction,
                MessageType = message.MessageType,
                TextBody = message.TextBody,
                Status = message.Status,
                ErrorMessage = message.ErrorMessage,
                SenderUserId = message.SenderUserId,
                SenderUserName = CurrentUserName,
                WhatsAppTimestamp = message.WhatsAppTimestamp
            });
        }

        // ── POST /api/conversations/{id}/read ─────────────────────────────────
        // Marks the conversation read in our CRM. Distinct from WhatsApp's own read receipts.
        [HttpPost("{id:guid}/read")]
        public async Task<IActionResult> MarkRead(Guid id)
        {
            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            // An assigned chat stays unread until its own salesperson opens it, so an Admin or manager
            // looking at it does not hide new customer messages from the salesperson.
            if (conversation.AssignedSalesAgentId != null && conversation.AssignedSalesAgentId != CurrentUserId)
                return Ok(new { success = true, cleared = false, unreadCount = conversation.UnreadCount });

            if (conversation.UnreadCount != 0)
            {
                conversation.UnreadCount = 0;
                conversation.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
                await _notifier.UnreadCountUpdatedAsync(conversation.Id, conversation.WhatsAppAccountId, 0, conversation.AssignedSalesAgentId);
            }

            return Ok(new { success = true, cleared = true, unreadCount = 0 });
        }

        // ── POST /api/conversations/{id}/assign ───────────────────────────────
        // Also covers transfer (new AgentId), unassign (null AgentId) and "take over" (AgentId = self).
        [HttpPost("{id:guid}/assign")]
        public async Task<IActionResult> Assign(Guid id, [FromBody] AssignConversationDto dto)
        {
            // Only admin, team leaders and the head move chats (a salesperson can't grab one by id)
            if (!WhatsAppAuthorization.CanAssignOrTransfer(CurrentRole))
                return Forbid();

            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();
            if (dto.AgentId.HasValue && !await CanSeeAgentAsync(dto.AgentId.Value))
                return BadRequest(new { error = "تقدر تحوّل بس لموظفين في فريقك" });
            if (!dto.AgentId.HasValue && (await VisibilityAsync()).Agents != null)
                return BadRequest(new { error = "اختار موظف تحوّل له المحادثة" });

            User? agent = null;
            if (dto.AgentId.HasValue)
            {
                // Someone who works chats: TeleSales, office Sales or the head TeleSales
                agent = await _context.Users.FirstOrDefaultAsync(u => u.Id == dto.AgentId.Value && u.IsActive
                                                                  && (u.Role == 3 || u.Role == 6 || u.Role == 8));
                if (agent == null) return BadRequest(new { error = "الموظف ده غير متاح لاستلام المحادثات" });
            }

            var previousAgentId = conversation.AssignedSalesAgentId;
            if (previousAgentId == dto.AgentId) return Ok(new { success = true, leadMoved = false });

            if (conversation.IntakeStatus == (byte)IntakeStatus.Collecting)
                conversation.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;   // a person took over from the AI assistant
            conversation.AssignedSalesAgentId = dto.AgentId;
            if (dto.AgentId.HasValue) conversation.PendingTeamManagerId = null; // no longer waiting
            conversation.UpdatedAt = DateTime.UtcNow;

            // The customer's lead follows the chat, so the new person can open and work it
            // (unless the lead is deliberately held by someone else)
            var leadMoved = false;
            Lead? lead = null;
            if (agent != null && conversation.LeadId != null)
            {
                lead = await _context.Leads.FirstOrDefaultAsync(l => l.Id == conversation.LeadId);
                var holderInactive = lead?.AssignedSalesId != null
                    && await _context.Users.AnyAsync(u => u.Id == lead.AssignedSalesId && !u.IsActive);
                if (lead != null && !lead.IsConverted && lead.AssignedSalesId != agent.Id
                    && (lead.AssignedSalesId == null || lead.AssignedSalesId == previousAgentId || holderInactive))
                {
                    var previousName = previousAgentId == null ? null
                        : await _context.Users.Where(u => u.Id == previousAgentId).Select(u => u.FullName).FirstOrDefaultAsync();
                    lead.AssignedSalesId = agent.Id;
                    lead.UpdatedAt = DateTime.UtcNow;
                    _context.LeadActivities.Add(new LeadActivity
                    {
                        Id = Guid.NewGuid(),
                        LeadId = lead.Id,
                        ActivityType = 8,
                        Description = previousName == null
                            ? $"تم تعيين العميل ومحادثة الواتساب لـ {agent.FullName} بواسطة {CurrentUserName}"
                            : $"تم تحويل العميل ومحادثة الواتساب من {previousName} إلى {agent.FullName} بواسطة {CurrentUserName}",
                        CreatedById = CurrentUserId,
                        CreatedByName = CurrentUserName,
                        ActorType = 1,
                        CreatedAt = DateTime.UtcNow
                    });
                    leadMoved = true;
                }
            }
            await _context.SaveChangesAsync();

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = previousAgentId == null ? "ConversationAssigned" : "ConversationTransferred",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                OldValueJson = previousAgentId?.ToString(),
                NewValueJson = dto.AgentId?.ToString(),
                CreatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            await _notifier.ConversationAssignedAsync(conversation.Id, conversation.WhatsAppAccountId, previousAgentId, dto.AgentId);

            if (agent != null && agent.Id != CurrentUserId)
            {
                try
                {
                    var customer = await _context.WhatsAppContacts.AsNoTracking()
                        .Where(c => c.Id == conversation.ContactId)
                        .Select(c => c.Name ?? c.WhatsAppPhoneNumber).FirstOrDefaultAsync();
                    await _notifications.SendAsync(agent.Id, "تم تحويل محادثة واتساب لك",
                        $"{customer} — بواسطة {CurrentUserName}", link: $"/Inbox/Index?c={conversation.Id}");
                }
                catch { /* the transfer is saved; a failed notification must not undo it */ }
            }

            return Ok(new { success = true, leadMoved });
        }

        // ── POST /api/conversations/{id}/block ───────────────────────────────
        // Cloud API cannot block at WhatsApp level. This CRM block rejects every outbound path,
        // hides the contact from the working inbox, and keeps future inbound messages in the archive.
        [HttpPost("{id:guid}/block")]
        public async Task<IActionResult> SetContactBlock(Guid id, [FromBody] SetContactBlockDto dto, CancellationToken ct)
        {
            if (!WhatsAppAuthorization.CanAssignOrTransfer(CurrentRole)) return Forbid();

            var conversation = await _context.WhatsAppConversations
                .Include(c => c.Contact)
                .FirstOrDefaultAsync(c => c.Id == id, ct);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation)) return Denied();
            if (conversation.Contact.IsBlocked == dto.Blocked)
                return Ok(new { conversation.Id, isBlocked = dto.Blocked });

            var now = DateTime.UtcNow;
            conversation.Contact.IsBlocked = dto.Blocked;
            conversation.Contact.BlockedAt = dto.Blocked ? now : null;
            conversation.Contact.BlockedByUserId = dto.Blocked ? CurrentUserId : null;
            conversation.Contact.UpdatedAt = now;

            var chats = await _context.WhatsAppConversations
                .Where(c => c.ContactId == conversation.ContactId)
                .ToListAsync(ct);
            foreach (var chat in chats)
            {
                chat.UnreadCount = 0;
                chat.UpdatedAt = now;
            }

            if (dto.Blocked)
            {
                var ids = chats.Select(c => c.Id).ToArray();
                await _context.AiOutboundIntents
                    .Where(i => ids.Contains(i.ConversationId) && (i.State == "Blocked" || i.State == "Queued"))
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, "Invalidated")
                        .SetProperty(i => i.ErrorCode, "ContactBlocked")
                        .SetProperty(i => i.CompletedAt, now), ct);
            }

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(), ActorId = CurrentUserId, ActorType = 1,
                EventType = dto.Blocked ? "WhatsAppContactBlocked" : "WhatsAppContactUnblocked",
                EntityType = "WhatsAppContact", EntityId = conversation.ContactId, CreatedAt = now
            });
            await _context.SaveChangesAsync(ct);

            foreach (var chat in chats)
                await _notifier.ConversationUpdatedAsync(chat.Id, chat.WhatsAppAccountId, chat.AssignedSalesAgentId);

            return Ok(new { conversation.Id, isBlocked = dto.Blocked });
        }

        // ── POST /api/conversations/start-for-lead/{leadId} ──────────────────
        // Opens the lead's WhatsApp chat, sending the approved opening template if needed
        [HttpPost("start-for-lead/{leadId:guid}")]
        public async Task<IActionResult> StartForLead(Guid leadId, [FromServices] LeadChatStarter starter)
        {
            var lead = await _context.Leads.FirstOrDefaultAsync(l => l.Id == leadId);
            if (lead == null) return NotFound(new { error = "العميل غير موجود" });
            if (lead.AssignedSalesId == null)
                return BadRequest(new { error = "العميل لسه مش متعيّن لموظف" });
            if (lead.AssignedSalesId != CurrentUserId && !await CanSeeAgentAsync(lead.AssignedSalesId.Value))
                return Forbid();

            var result = await starter.StartAsync(lead, CurrentUserId, CurrentUserName);
            return result.Success
                ? Ok(new { conversationId = result.ConversationId, templateSent = result.TemplateSent })
                : BadRequest(new { error = result.Error, conversationId = result.ConversationId });
        }

        // ── Ready-made messages (templates) for a closed chat ─────────────────
        // WhatsApp only takes an approved template once 24 hours passed since the customer wrote.
        // The list is the number's own approved templates in WhatsApp Manager; the variables come pre-filled
        // (client name, the booking's day and time, the agent's name) and the TeleSales can edit them.

        private const string ClosedOnlyError = "المحادثة لسه مفتوحة — اكتب للعميل عادي";

        private async Task<List<WhatsAppTemplateInfo>?> ApprovedTemplatesAsync(WhatsAppAccount account, Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
        {
            var key = "wa-templates-" + account.WabaId;
            if (cache.TryGetValue(key, out List<WhatsAppTemplateInfo>? cached)) return cached;
            var all = await _cloudApi.ListTemplatesAsync(account.WabaId);
            if (all == null) return null;
            var usable = all.Where(t => t.Status == "APPROVED" && t.Name != "hello_world").OrderBy(t => t.Name).ToList();
            cache.Set(key, usable, TimeSpan.FromMinutes(5));
            return usable;
        }

        // Which {{n}} are the booking's day / time (taken from the حجز, not typed)
        private static List<bool> BookingParams(string body, int count)
        {
            var flags = new List<bool>();
            for (var n = 1; n <= count; n++)
            {
                var at = body.IndexOf("{{" + n + "}}", StringComparison.Ordinal);
                var before = at < 0 ? "" : body[Math.Max(0, at - 14)..at];
                flags.Add(!before.Contains("معاك") && !before.Contains("أ/") && !before.Contains("ا/")
                          && (before.Contains("يوم") || before.Contains("الساعة") || before.Contains("الساعه")));
            }
            return flags;
        }

        // Pre-fill each {{n}} from the words just before it
        private static List<string> SuggestParams(string body, int count, string? clientName, string? agentName, DateTime? appointment)
        {
            var ar = new System.Globalization.CultureInfo("ar-EG");
            var first = string.IsNullOrWhiteSpace(clientName) ? "" : clientName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (first.Any(char.IsDigit)) first = "";
            var values = new List<string>();
            for (var n = 1; n <= count; n++)
            {
                var at = body.IndexOf("{{" + n + "}}", StringComparison.Ordinal);
                var before = at < 0 ? "" : body[Math.Max(0, at - 14)..at];
                values.Add(
                    before.Contains("معاك") ? (agentName ?? "")
                    : before.Contains("أ/") || before.Contains("ا/") ? first
                    : before.Contains("يوم") ? (appointment?.ToString("dddd d/M", ar) ?? "")
                    : before.Contains("الساعة") || before.Contains("الساعه") ? (appointment?.ToString("h:mm tt", ar) ?? "")
                    : "");
            }
            return values;
        }

        // ── GET /api/conversations/{id}/templates ─────────────────────────────
        [HttpGet("{id:guid}/templates")]
        public async Task<IActionResult> Templates(Guid id, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
        {
            var conversation = await _context.WhatsAppConversations.AsNoTracking()
                .Include(c => c.WhatsAppAccount).Include(c => c.Contact).Include(c => c.Lead).Include(c => c.AssignedSalesAgent)
                .FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation)) return Denied();
            if (conversation.Contact.IsBlocked) return BadRequest(new { error = BlockedContactError });
            if (await WindowClosesAtAsync(conversation.Id) != null) return BadRequest(new { error = ClosedOnlyError });

            var templates = await ApprovedTemplatesAsync(conversation.WhatsAppAccount, cache);
            if (templates == null) return StatusCode(502, new { error = "تعذر جلب الرسائل الجاهزة من واتساب — جرّب تاني" });

            var agentName = conversation.AssignedSalesAgent?.DisplayNameAr
                ?? await _context.Users.Where(u => u.Id == CurrentUserId).Select(u => u.FullNameAr ?? u.FullName).FirstOrDefaultAsync();
            var clientName = conversation.Lead?.FullName ?? conversation.IntakeName;
            var booking = conversation.Lead?.Status == 5 ? conversation.Lead.AppointmentDate : null;
            return Ok(templates.Select(t =>
            {
                var fromBooking = BookingParams(t.Body, t.ParamCount);
                return new
                {
                    t.Name,
                    t.Language,
                    t.Body,
                    t.ParamCount,
                    t.Buttons,
                    Suggested = SuggestParams(t.Body, t.ParamCount, clientName, agentName, booking),
                    FromBooking = fromBooking,
                    // The booking confirmation needs a حجز with its day and time
                    NeedsBooking = fromBooking.Any(f => f) && booking == null
                };
            }));
        }

        // ── POST /api/conversations/{id}/template ─────────────────────────────
        [HttpPost("{id:guid}/template")]
        public async Task<IActionResult> SendTemplate(Guid id, [FromBody] SendTemplateDto dto, [FromServices] Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
        {
            var conversation = await _context.WhatsAppConversations
                .Include(c => c.WhatsAppAccount).Include(c => c.Contact)
                .FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation)) return Denied();
            if (conversation.Contact.IsBlocked) return BadRequest(new { error = BlockedContactError });
            if (await WindowClosesAtAsync(conversation.Id) != null) return BadRequest(new { error = ClosedOnlyError });

            var templates = await ApprovedTemplatesAsync(conversation.WhatsAppAccount, cache);
            var template = templates?.FirstOrDefault(t => t.Name == dto.Name && t.Language == dto.Language);
            if (template == null) return BadRequest(new { error = "الرسالة دي مش موجودة أو مش متوافق عليها على الرقم ده" });
            var values = (dto.Params ?? new List<string>()).Select(v => (v ?? "").Trim()).ToList();
            if (values.Count != template.ParamCount || values.Any(v => v.Length == 0 || v.Length > 200))
                return BadRequest(new { error = "املى كل الخانات قبل الإرسال" });

            // The booking's day / time always come from the حجز itself
            var fromBooking = BookingParams(template.Body, template.ParamCount);
            if (fromBooking.Any(f => f))
            {
                var lead = conversation.LeadId == null ? null : await _context.Leads.AsNoTracking().FirstOrDefaultAsync(l => l.Id == conversation.LeadId);
                var booking = lead?.Status == 5 ? lead.AppointmentDate : null;
                if (booking == null) return BadRequest(new { error = "اعمل حجز الأول (🏢 حجز) عشان اليوم والساعة يتاخدوا منه" });
                var fromLead = SuggestParams(template.Body, template.ParamCount, null, null, booking);
                for (var n = 0; n < values.Count; n++) if (fromBooking[n]) values[n] = fromLead[n];
            }

            var text = template.Body;
            for (var n = 0; n < values.Count; n++) text = text.Replace("{{" + (n + 1) + "}}", values[n]);

            if (conversation.IntakeStatus == (byte)IntakeStatus.Collecting)
                conversation.IntakeStatus = (byte)IntakeStatus.StoppedByStaff;   // a person took over from the AI assistant
            var now = DateTime.UtcNow;
            var message = new WhatsAppMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversation.Id,
                WhatsAppAccountId = conversation.WhatsAppAccountId,
                Direction = (byte)MessageDirection.Outgoing,
                MessageType = (byte)WhatsAppMessageType.Text,
                MessageSource = (byte)MessageSource.CloudApi,
                TextBody = text.Length > 4000 ? text[..4000] : text,
                SenderUserId = CurrentUserId,
                Status = (byte)MessageStatus.Queued,
                WhatsAppTimestamp = now,
                CreatedAt = now
            };
            _context.WhatsAppMessages.Add(message);
            conversation.LastMessageAt = now;
            conversation.UpdatedAt = now;
            await _context.SaveChangesAsync();

            var result = await _cloudApi.SendTemplateMessageAsync(conversation.WhatsAppAccount.PhoneNumberId,
                conversation.Contact.WhatsAppPhoneNumber, template.Name, template.Language, values);
            message.Status = result.Success ? (byte)MessageStatus.Sent : (byte)MessageStatus.Failed;
            message.WhatsAppMessageId = result.WhatsAppMessageId;
            message.ErrorCode = result.ErrorCode;
            message.ErrorMessage = result.ErrorMessage;
            await _context.SaveChangesAsync();
            await _notifier.NewMessageAsync(message, conversation.AssignedSalesAgentId, CurrentUserName);

            if (!result.Success) return BadRequest(new { error = result.ErrorMessage ?? "واتساب رفض الرسالة", messageId = message.Id });
            return Ok(new { success = true, messageId = message.Id });
        }

        // ── POST /api/conversations/{id}/outcome ──────────────────────────────
        // The single "حالة العميل" choice: بانتظار العميل / متابعة (+ time) / حجز (+ time) / حضر للمكتب / خسارة (+ reason)
        [HttpPost("{id:guid}/outcome")]
        public async Task<IActionResult> SetOutcome(Guid id, [FromBody] SetOutcomeDto dto,
                                                    [FromServices] CustomerOutcomeService outcomes)
        {
            var conversation = await _context.WhatsAppConversations.Include(c => c.Contact).FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            DateTime? at = null;
            if (!string.IsNullOrWhiteSpace(dto.At))
            {
                if (!DateTime.TryParse(dto.At, System.Globalization.CultureInfo.InvariantCulture,
                        dto.Outcome == CustomerOutcomeService.FollowUp
                            ? System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal
                            : System.Globalization.DateTimeStyles.None, out var parsed))
                    return BadRequest(new { error = "التاريخ مش صحيح" });
                at = dto.Outcome == CustomerOutcomeService.FollowUp ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc) : DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
            }

            var error = await outcomes.ApplyAsync(conversation, dto.Outcome, at, dto.Reason, CurrentUserId, CurrentUserName);
            if (error != null) return BadRequest(new { error });

            await _notifier.ConversationUpdatedAsync(conversation.Id, conversation.WhatsAppAccountId, conversation.AssignedSalesAgentId);
            return Ok(new { success = true, leadId = conversation.LeadId });
        }

        // ── PATCH /api/conversations/{id}/status ──────────────────────────────
        [HttpPatch("{id:guid}/status")]
        public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] UpdateConversationStatusDto dto)
        {
            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            conversation.Status = dto.Status;
            conversation.UpdatedAt = DateTime.UtcNow;
            if (dto.Status == (byte)ConversationStatus.Closed)
                conversation.ClosedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            await _notifier.ConversationUpdatedAsync(conversation.Id, conversation.WhatsAppAccountId, conversation.AssignedSalesAgentId);

            return Ok(new { success = true });
        }

        // ── PATCH /api/conversations/{id}/leadstage ───────────────────────────
        [HttpPatch("{id:guid}/leadstage")]
        public async Task<IActionResult> UpdateLeadStage(Guid id, [FromBody] UpdateLeadStageDto dto)
        {
            if (dto.LeadStage == (byte)LeadStage.Lost && string.IsNullOrWhiteSpace(dto.LostReason))
                return BadRequest(new { error = "سبب الخسارة مطلوب" });

            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var previousStage = conversation.LeadStage;
            conversation.LeadStage = dto.LeadStage;
            conversation.LostReason = dto.LeadStage == (byte)LeadStage.Lost ? dto.LostReason : null;
            conversation.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "LeadStageChanged",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                OldValueJson = previousStage.ToString(),
                NewValueJson = dto.LeadStage.ToString(),
                CreatedAt = DateTime.UtcNow
            });
            await _context.SaveChangesAsync();

            await _notifier.ConversationUpdatedAsync(conversation.Id, conversation.WhatsAppAccountId, conversation.AssignedSalesAgentId);

            return Ok(new { success = true });
        }

        // ── GET /api/conversations/{id}/notes ─────────────────────────────────
        [HttpGet("{id:guid}/notes")]
        public async Task<IActionResult> GetNotes(Guid id)
        {
            var conversation = await _context.WhatsAppConversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var notes = await _context.ConversationNotes
                .AsNoTracking()
                .Where(n => n.ConversationId == id)
                .OrderByDescending(n => n.CreatedAt)
                .Select(n => new ConversationNoteDto
                {
                    Id = n.Id,
                    Body = n.Body,
                    AuthorName = n.Author.FullName,
                    CreatedAt = n.CreatedAt
                })
                .ToListAsync();

            return Ok(notes);
        }

        // ── POST /api/conversations/{id}/notes ────────────────────────────────
        [HttpPost("{id:guid}/notes")]
        public async Task<IActionResult> AddNote(Guid id, [FromBody] AddConversationNoteDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var note = new ConversationNote
            {
                Id = Guid.NewGuid(),
                ConversationId = id,
                AuthorId = CurrentUserId,
                Body = dto.Body,
                CreatedAt = DateTime.UtcNow
            };
            _context.ConversationNotes.Add(note);

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "InternalNoteAdded",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                CreatedAt = DateTime.UtcNow
            });

            await _context.SaveChangesAsync();

            return Ok(new ConversationNoteDto
            {
                Id = note.Id,
                Body = note.Body,
                AuthorName = CurrentUserName,
                CreatedAt = note.CreatedAt
            });
        }

        // ── POST /api/conversations/{id}/followups ────────────────────────────
        [HttpPost("{id:guid}/followups")]
        public async Task<IActionResult> CreateFollowUp(Guid id, [FromBody] CreateFollowUpDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var conversation = await _context.WhatsAppConversations.FirstOrDefaultAsync(c => c.Id == id);
            if (conversation == null) return NotFound();
            if (!await CanSeeAsync(conversation))
                return Denied();

            var assignedToId = dto.AssignedToId ?? conversation.AssignedSalesAgentId ?? CurrentUserId;

            var followUp = new ConversationFollowUp
            {
                Id = Guid.NewGuid(),
                ConversationId = id,
                AssignedToId = assignedToId,
                CreatedById = CurrentUserId,
                DueAt = dto.DueAt,
                Status = (byte)FollowUpStatus.Pending,
                Notes = dto.Notes,
                CreatedAt = DateTime.UtcNow
            };
            _context.ConversationFollowUps.Add(followUp);

            _context.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                ActorId = CurrentUserId,
                ActorType = 1,
                EventType = "FollowUpCreated",
                EntityType = "WhatsAppConversation",
                EntityId = conversation.Id,
                CreatedAt = DateTime.UtcNow
            });

            await _context.SaveChangesAsync();

            return Ok(new { success = true, id = followUp.Id });
        }
    }
}
