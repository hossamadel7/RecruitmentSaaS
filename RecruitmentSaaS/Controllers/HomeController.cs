using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;
using RecruitmentSaaS.Services;

namespace RecruitmentSaaS.Controllers
{
    [AllowAnonymous]
    public class HomeController : Controller
    {
        private readonly RecruitmentCrmContext _context;
        private readonly ILogger<HomeController> _logger;
        private readonly INotificationService _notifications;

        public HomeController(RecruitmentCrmContext context, ILogger<HomeController> logger,
                              INotificationService notifications)
        {
            _context = context;
            _logger = logger;
            _notifications = notifications;
        }

        // ── GET / ─────────────────────────────────────────────────────────
        public async Task<IActionResult> Index([FromQuery(Name = "ref")] string? salesRef)
        {
            RememberSalesRef(salesRef);

            ViewBag.Branches = await _context.Branches
                .Where(b => b.IsActive)
                .OrderBy(b => b.Name)
                .ToListAsync();

            ViewBag.JobPackages = await _context.JobPackages
                .Where(j => j.IsActive)
                .OrderBy(j => j.DestinationCountry)
                .ThenBy(j => j.JobTitle)
                .ToListAsync();

            return View();
        }

        // ── GET /register — standalone registration page (form only) ─────
        // ── GET /register/{team} — a TeleSales team's own form ───────────
        [HttpGet("/register/{team?}")]
        [HttpGet("/Home/Register")]
        public async Task<IActionResult> Register(string? team, [FromQuery(Name = "ref")] string? salesRef)
        {
            TeamLeadForm? teamForm = null;
            if (!string.IsNullOrWhiteSpace(team))
            {
                // Unknown/disabled team links 404 so a broken link gets noticed instead of silently losing the team
                teamForm = await FindTeamFormAsync(team);
                if (teamForm == null)
                    return NotFound();
                ViewBag.TeamSlug = team.Trim().ToLowerInvariant();
            }

            RememberSalesRef(salesRef);
            return View();
        }

        /// <summary>Marks a chat that came from the page's WhatsApp button (see WhatsAppWebhookProcessor).</summary>
        public const string DirectWhatsAppTag = "من صفحة التسجيل";



        private Task<TeamLeadForm?> FindTeamFormAsync(string slug)
        {
            slug = slug.Trim().ToLowerInvariant();
            return _context.TeamLeadForms
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.Slug == slug && f.Manager.IsActive && f.Manager.Role == 7);
        }

        // لو في ref — نحتفظ بيه في الـ Cookie عشان الـ SubmitLead يقراه
        private void RememberSalesRef(string? salesRef)
        {
            if (!string.IsNullOrWhiteSpace(salesRef)
                && Guid.TryParse(salesRef, out var salesId))
            {
                Response.Cookies.Append("sales_ref", salesId.ToString(), new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Expires = DateTimeOffset.UtcNow.AddHours(2)
                });
            }
        }

        // ── POST /Home/SubmitLead ─────────────────────────────────────────
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SubmitLead(
            string fullName,
            string phone,
            byte? age,
            string? interestedJobTitle,
            string? notes,
            string? returnTo,
            string? team,
            Guid? formVisitId = null)
        {
            // Errors go back to whichever page the form was on (and are counted on the form visit)
            IActionResult BackToForm()
            {
                RecordVisitError(formVisitId, TempData.Peek("FormError")?.ToString()); // Peek: the form still has to show it
                return !string.IsNullOrWhiteSpace(team) ? Redirect("/register/" + Uri.EscapeDataString(team))
                    : returnTo == "register" ? Redirect("/register")
                    : RedirectToAction("Index");
            }

            if (age is null or < MinAge or > MaxAge)
            {
                TempData["FormError"] = "من فضلك اختر السن";
                return BackToForm();
            }
            if (string.IsNullOrWhiteSpace(fullName) || fullName.Trim().Length < 2)
            {
                TempData["FormError"] = "من فضلك اكتب اسمك";
                return BackToForm();
            }
            if (string.IsNullOrWhiteSpace(interestedJobTitle) || interestedJobTitle.Trim().Length < 2)
            {
                TempData["FormError"] = "من فضلك اكتب الوظيفة المطلوبة";
                return BackToForm();
            }

            // 1. Find first active branch
            var activeBranches = await _context.Branches
                .Where(b => b.IsActive)
                .OrderBy(b => b.Name)
                .ToListAsync();

            var resolvedBranchId = activeBranches.Count > 0
                ? activeBranches[0].Id
                : (Guid?)null;

            if (resolvedBranchId == null)
            {
                TempData["FormError"] = "لا يوجد فرع متاح";
                return BackToForm();
            }

            // 2. Determine RegisteredById (first admin)
            var systemUserId = await _context.Users
                .Where(u => u.Role == 1 && u.IsActive)
                .OrderBy(u => u.CreatedAt)
                .Select(u => (Guid?)u.Id)
                .FirstOrDefaultAsync();

            if (systemUserId == null)
            {
                TempData["FormError"] = "حدث خطأ في النظام";
                return BackToForm();
            }

            var settings = await _context.LeadFormSettings.AsNoTracking().FirstOrDefaultAsync();
            var isSenior = age.Value >= (settings?.SeniorAgeThreshold ?? DefaultSeniorAgeThreshold);
            var teamForm = string.IsNullOrWhiteSpace(team) ? null : await FindTeamFormAsync(team);

            // 3. Duplicate phone — silent success (same number in any format = same person)
            phone = PhoneNumbers.Normalize(phone);
            if (!PhoneNumbers.IsValid(phone))
            {
                TempData["FormError"] = "رقم الهاتف غير صحيح";
                return BackToForm();
            }
            // Cut to the database limits so an over-long field can never fail the whole registration
            fullName = fullName?.Trim() ?? "";
            if (fullName.Length > 200) fullName = fullName[..200];
            interestedJobTitle = interestedJobTitle?.Trim();
            if (interestedJobTitle?.Length > 200) interestedJobTitle = interestedJobTitle[..200];
            var phoneVariants = PhoneNumbers.StoredVariants(phone);
            if (await _context.Leads.AnyAsync(l => phoneVariants.Contains(l.Phone)))
            {
                var dupUrl = isSenior
                    ? BuildWhatsAppUrl(settings, teamForm, fullName, age.Value, interestedJobTitle, referenceCode: null, aiUnderAgeRoute: false)
                    : BuildWhatsAppUrl(settings, teamForm, fullName, age.Value, interestedJobTitle, referenceCode: null, aiUnderAgeRoute: true);
                await RecordVisitOutcomeAsync(formVisitId, 2, null, dupUrl != null);
                return ThankYou(dupUrl);
            }

            await using var assignmentTransaction = await _context.Database.BeginTransactionAsync();

            // 4. مين ياخد الـ Lead
            Guid? assignedSalesId = null;
            Guid? assignedAiSalesAgentId = null;
            if (isSenior && teamForm != null)
            {
                // فورم الفريق: الكبار (>= السن المحدد) يتوزعوا بالدور على تيلي سيلز الفريق،
                // والباقي يفضلوا مع مدير الفريق بس (مش في الـ Pool)
                // Under the age: the team's "أقل من السن" rotation; nobody set there = waits with the team leader
                assignedSalesId = await LeadDistributor.NextInTeamAsync(_context, teamForm.ManagerId, isSenior);
                Response.Cookies.Delete("sales_ref");
            }
            else if (isSenior && Request.Cookies.TryGetValue("sales_ref", out var refCookie)
                && Guid.TryParse(refCookie, out var refSalesId))
            {
                // تحقق إن الـ User ده موجود وـ Role = 3 (TeleSales)
                var salesExists = await _context.Users
                    .AnyAsync(u => u.Id == refSalesId
                               && u.Role == 3
                               && u.IsActive);

                if (salesExists)
                    assignedSalesId = refSalesId;

                // امسح الـ Cookie بعد الاستخدام
                Response.Cookies.Delete("sales_ref");
            }

            // No shared pool anymore: general-form leads go straight to the next TeleSales in rotation
            if (isSenior && teamForm == null && assignedSalesId == null)
                assignedSalesId = await LeadDistributor.NextTeleSalesAsync(_context, _context.Users, LeadDistributor.AllScope);

            // Every lead below the threshold belongs to the AI agent for the WhatsApp number.
            // The durable conversation assignment is created as soon as the customer opens the chat.
            if (!isSenior)
            {
                Response.Cookies.Delete("sales_ref");
                var aiAccount = await FindWhatsAppAccountAsync(SalesWhatsAppNumber(settings, teamForm));
                if (aiAccount != null)
                    assignedAiSalesAgentId = await _context.AiSalesAgents.AsNoTracking()
                        .Where(a => a.WhatsAppAccountId == aiAccount.Id && !a.Paused && a.Mode == AiSalesMode.Shadow)
                        .OrderBy(a => a.CreatedAt).Select(a => (Guid?)a.Id).FirstOrDefaultAsync();
            }

            // 5. Create Lead
            var leadId = Guid.NewGuid();
            var now = DateTime.UtcNow;

            // 6. WhatsApp redirect for applicants at/above the age threshold. If the number is one of
            //    our connected WhatsApp accounts and the lead has an agent, attach a handoff reference so
            //    the incoming chat lands in the Inbox already linked to this lead and assigned to that agent.
            string? whatsAppUrl = null;
            WhatsAppHandoff? handoff = null;
            if (isSenior || assignedAiSalesAgentId != null)
            {
                var account = isSenior && assignedSalesId.HasValue || !isSenior && assignedAiSalesAgentId.HasValue
                    ? await FindWhatsAppAccountAsync(SalesWhatsAppNumber(settings, teamForm))
                    : null;
                var referenceCode = isSenior && account != null ? await WhatsAppHandoffCodes.GenerateUniqueAsync(_context) : null;

                whatsAppUrl = BuildWhatsAppUrl(settings, teamForm, fullName, age.Value, interestedJobTitle, referenceCode, !isSenior);

                if (isSenior && account != null && referenceCode != null && whatsAppUrl != null)
                {
                    handoff = new WhatsAppHandoff
                    {
                        Id = Guid.NewGuid(),
                        LeadId = leadId,
                        WhatsAppAccountId = account.Id,
                        AssignedSalesAgentId = assignedSalesId!.Value,
                        ReferenceCode = referenceCode,
                        // Never let a long link block the registration (the customer still gets the full link)
                        GeneratedWhatsAppUrl = whatsAppUrl.Length > 2000 ? whatsAppUrl[..2000] : whatsAppUrl,
                        Status = (byte)HandoffStatus.Sent,
                        CreatedAt = now,
                        SentAt = now
                    };
                }
            }

            _context.Leads.Add(new Lead
            {
                Id = leadId,
                BranchId = resolvedBranchId.Value,
                RegisteredById = systemUserId.Value,
                FullName = fullName,
                Phone = phone,
                LeadSource = 2,  // موقع إلكتروني
                Status = 1,  // New
                Age = age,
                InterestedJobTitle = interestedJobTitle,
                InterestedCountry = isSenior ? "تركيا" : "عمان",
                Notes = notes?.Trim(),
                AssignedSalesId = assignedSalesId, // ← TeleSales — null لو مفيش ref
                AssignedAiSalesAgentId = assignedAiSalesAgentId,
                TeamManagerId = teamForm?.ManagerId,
                CreatedAt = now
            });

            if (handoff != null)
                _context.WhatsAppHandoffs.Add(handoff);

            await _context.SaveChangesAsync();
            await assignmentTransaction.CommitAsync();

            if (teamForm != null)
                await NotifyTeamAsync(teamForm.ManagerId, assignedSalesId, leadId, fullName, age.Value);
            else if (assignedSalesId.HasValue)
            {
                try
                {
                    await _notifications.SendAsync(assignedSalesId.Value, "عميل جديد تم تعيينه لك",
                        $"{fullName} — السن {age} — من نموذج التسجيل", link: $"/TeleSales/LeadDetail/{leadId}");
                }
                catch (Exception ex) { _logger.LogError(ex, "Failed to notify about lead {LeadId}", leadId); }
            }

            await RecordVisitOutcomeAsync(formVisitId, 1, leadId, whatsAppUrl != null);
            return ThankYou(whatsAppUrl);
        }

        // ── Form visit tracking (anonymous; see FormTrackingController) ──────
        private void RecordVisitError(Guid? visitId, string? error)
        {
            if (visitId == null) return;
            try
            {
                var visit = _context.FormVisits.FirstOrDefault(v => v.Id == visitId);
                if (visit == null) return;
                visit.ErrorCount++;
                visit.LastError = string.IsNullOrWhiteSpace(error) ? null : (error.Length > 200 ? error[..200] : error);
                visit.LastSeenAt = DateTime.UtcNow;
                _context.SaveChanges();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not record a form error for visit {VisitId}", visitId); }
        }

        private async Task RecordVisitOutcomeAsync(Guid? visitId, byte outcome, Guid? leadId, bool whatsApp)
        {
            if (visitId == null) return;
            try
            {
                var visit = await _context.FormVisits.FirstOrDefaultAsync(v => v.Id == visitId);
                if (visit == null) return;
                visit.SubmittedAt = DateTime.UtcNow;
                visit.LastSeenAt = visit.SubmittedAt.Value;
                visit.Outcome = outcome;
                visit.LeadId = leadId;
                visit.WhatsAppRedirect = whatsApp;
                await _context.SaveChangesAsync();
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not record the form outcome for visit {VisitId}", visitId); }
        }

        public const byte MinAge = 18;
        public const byte MaxAge = 65;
        public const byte DefaultSeniorAgeThreshold = 45;

        // The team's own rotation (order and leads-per-turn set by the manager on "توزيع الليدز")
        private Task<Guid?> NextTeamMemberAsync(Guid managerId) =>
            LeadDistributor.NextTeleSalesAsync(_context, _context.Users.Where(u => (u.ManagerId == managerId || u.TeamMemberships.Any(m => m.ManagerId == managerId))),
                LeadDistributor.TeamScope(managerId));

        private async Task NotifyTeamAsync(Guid managerId, Guid? assignedSalesId, Guid leadId, string fullName, byte age)
        {
            try
            {
                if (assignedSalesId.HasValue)
                    await _notifications.SendAsync(assignedSalesId.Value,
                        "ليد جديد من فورم الفريق",
                        $"{fullName} — السن {age} — تم تعيينه لك وهيكلمك على واتساب",
                        link: $"/TeleSales/LeadDetail/{leadId}");
                else
                    await _notifications.SendAsync(managerId,
                        "ليد جديد في فورم الفريق",
                        $"{fullName} — السن {age}",
                        link: "/TeleSalesManager/TeamFormLeads?member=unassigned");
            }
            catch (Exception ex)
            {
                // The lead is already saved; a failed notification must not fail the public form
                _logger.LogError(ex, "Failed to send team-form notification for lead {LeadId}", leadId);
            }
        }

        private IActionResult ThankYou(string? whatsAppUrl)
        {
            if (whatsAppUrl != null)
                TempData["WhatsAppUrl"] = whatsAppUrl;
            return RedirectToAction("ThankYou");
        }

        private static string Digits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());

        // The team's own number on a team form, otherwise the global sales number
        private static string SalesWhatsAppNumber(LeadFormSetting? settings, TeamLeadForm? teamForm) =>
            Digits(!string.IsNullOrWhiteSpace(teamForm?.WhatsAppNumber)
                ? teamForm.WhatsAppNumber
                : settings?.SalesWhatsAppNumber);

        private async Task<WhatsAppAccount?> FindWhatsAppAccountAsync(string number)
        {
            if (number.Length == 0) return null;
            var accounts = await _context.WhatsAppAccounts.AsNoTracking().Where(a => a.IsActive).ToListAsync();
            return accounts.FirstOrDefault(a => Digits(a.DisplayPhoneNumber) == number);
        }

        private static string? BuildWhatsAppUrl(LeadFormSetting? settings, TeamLeadForm? teamForm,
                                                string fullName, byte age, string? jobTitle, string? referenceCode,
                                                bool aiUnderAgeRoute)
        {
            var number = SalesWhatsAppNumber(settings, teamForm);
            if (number.Length == 0) return null;

            var message = (settings?.SalesWhatsAppMessage ?? DefaultSalesWhatsAppMessage)
                .Replace("{name}", fullName)
                .Replace("{age}", age.ToString())
                .Replace("{job}", string.IsNullOrWhiteSpace(jobTitle) ? "—" : jobTitle);

            // Matched by WhatsAppWebhookProcessor.TryConnectHandoffAsync — keep the "REF-XXXXXX" format
            if (referenceCode != null)
                message += $"\nReference: #{referenceCode}";
            if (aiUnderAgeRoute)
                message += $"\n{AiUnderAgeTag}";

            return $"https://wa.me/{number}?text={Uri.EscapeDataString(message)}";
        }

        public const string DefaultSalesWhatsAppMessage =
            "السلام عليكم، أنا {name} وسجلت على موقع الفهد العربي. السن: {age} — الوظيفة المطلوبة: {job}";
        public const string AiUnderAgeTag = "مسار عمان";

        // ── GET /Home/ThankYou ────────────────────────────────────────────
        public IActionResult ThankYou()
        {
            ViewBag.WhatsAppUrl = TempData["WhatsAppUrl"] as string;
            return View();
        }

        // ── GET /Home/Privacy ────────────────────────────────────────────
        public IActionResult Privacy() => View();

        // ── GET /Home/Terms ──────────────────────────────────────────────
        public IActionResult Terms() => View();

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error() =>
            View(new RecruitmentSaaS.Models.ErrorViewModel
            {
                RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
            });
    }
}
