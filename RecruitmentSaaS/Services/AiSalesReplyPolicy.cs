using RecruitmentSaaS.Models.Entities;
using System.Text.RegularExpressions;

namespace RecruitmentSaaS.Services;

/// <summary>Conservative draft routing, not a booking or an employment decision.</summary>
public static class AiSalesReplyPolicy
{
    public static AiDraftProposal? Create(AiSalesContext context)
    {
        var latest = context.RecentMessages.LastOrDefault();
        var language = context.Language ?? "ar-EG";
        if (language == "ar-EG") return CreateEgyptian(context);
        if (latest?.Speaker != "customer" || latest.Type is not ("Text" or "TranscribedAudio")) return null;
        var text = IntakeScript.Normalize(latest.Text);
        if (IntakeScript.NotInterested(text) || Regex.IsMatch(text, @"\b(?:unsubscribe|not interested|do not contact|stop messaging|stop contacting)\b|لا اريد التواصل|لا ارغب|mesh mehtam|msh mehtam"))
            return Local(AiSalesLanguage.SafeLocal("stop", language), "stop", "Customer contact refusal; staff stop workflow required.");
        if (IntakeScript.WantsPerson(text) || Regex.IsMatch(text, @"\b(?:speak to (?:a |an )?(?:human|person|agent)|talk to (?:a |an )?(?:human|person|agent)|human agent)\b|موظف بشري|التحدث الي موظف|akallem (?:7ad|had|mowazaf)"))
            return Local(AiSalesLanguage.SafeLocal("handoff", language), "handoff", "Customer requested staff; no further intake required.");
        if (Regex.IsMatch(text.Trim(), @"^(?:i(?:'ll| will) think (?:about it)?|let me think|hafakar|hafakkar|سافكر|سافكر في الامر)[.! ]*$"))
            return new(AiSalesLanguage.SafeLocal("thinking", language), "acknowledgement", "Customer needs time; no pressure.", false, [], "local-policy");
        return null; // Business replies must be generated in the customer's language from current facts.
    }
    /// <summary>Saudi, Armenia, free visas, the Gulf or Europe. Turkey is not here: an under-45 lead asking about Turkey
    /// is told Turkey takes 45+ and offered Oman by the model. Takes normalized text (IntakeScript.Normalize).</summary>
    internal static bool AsksAboutOtherMarket(string text, string destination) =>
        Regex.IsMatch(text, @"(?<!\p{L})(?:ال)?(?:سعودي\p{L}*|ارميني\p{L}*|ارمين\p{L}*|امارات|كويت|قطر|اوروبا|روسيا|دبي|ليبيا|العراق|الاردن)(?!\p{L})|(?:تاشير\p{L}*|فيزا|فيز)\s+حر\p{L}*");

    private static AiDraftProposal? CreateEgyptian(AiSalesContext context)
    {
        var latest = context.RecentMessages.LastOrDefault();
        if (latest?.Speaker != "customer" || latest.Type is not ("Text" or "TranscribedAudio")) return null;
        var text = IntakeScript.Normalize(latest.Text);
        // A refusal takes precedence even if the same message also asks for a person.
        if (IntakeScript.NotInterested(text))
            return Local("حاضر يا فندم، نحترم رغبتك في عدم المتابعة.", "stop", "Customer declined contact; staff must handle the stop request.");
        if (IntakeScript.WantsPerson(text))
            return Local("حاضر يا فندم، طلبك محتاج متابعة من موظف.", "handoff", "Customer requested a person; do not condition handoff on another sales question.");
        // Owner's rule: the AI sells only the lead's destination; any other market goes to a salesperson.
        if (context.DestinationCountry is "عمان" or "تركيا" && AsksAboutOtherMarket(text, context.DestinationCountry))
            return Local("تمام يا فندم، هخلّي زميلي في فريق المبيعات يكلم حضرتك عن الفرص دي بالتفصيل.", "handoff",
                "Customer asked about a market other than the lead's destination; sales handles other countries.");

        // Bounded conversational acts: do not let a generic sales pitch override a request for time.
        // A mixed question (e.g. "هفكر بس السكن عليكم؟") must still reach the provider.
        var plain = Regex.Replace(text, @"[^\p{L}\p{N}\s]", " ");
        plain = Regex.Replace(plain, @"\s+", " ").Trim();
        if (Regex.IsMatch(plain, @"^(?:طيب |تمام |انا )?(?:هفكر|حافكر|هفكر شويه|هفكر وارد عليك|هفكر و ارد عليك|محتاج وقت افكر|محتاج وقت|خليني افكر)(?: يا فندم)?$"))
            return new("تمام يا فندم خد وقتك براحتك، وأنا معاك في أي وقت 🤝",
                "acknowledgement", "Customer requests time; no sales pitch or contact-stop action.", false, [], "local-policy");

        var previousReply = context.RecentMessages.LastOrDefault(m => m.Speaker != "customer")?.Text ?? "";
        var feeContext = Has(text, "رسوم", "تكلف", "35000", "٣٥٠٠٠") || Has(IntakeScript.Normalize(previousReply), "رسوم", "35000", "٣٥٠٠٠");
        var priceConcern = Has(text, "غالي", "كتير", "كثير", "مبلغ كبير", "مش معايا المبلغ");
        var questionOrNegation = Has(text, "مش غالي", "مش كتير", "مش كثير", "مش كبير", "كام", "امتي", "ليه", "ازاي", "هل", "؟", "?");
        if (feeContext && priceConcern && !questionOrNegation)
        {
            var discountPolicy = context.Knowledge.FirstOrDefault(k => k.Kind == AiKnowledgeKind.Fact && k.ValidUntil > DateTime.UtcNow &&
                IntakeScript.Normalize(k.Content).Contains(IntakeScript.Normalize("الخصم يمكن طلبه من الإدارة، ولا تؤكد خصمًا قبل اعتماده")));
            return discountPolicy == null
                ? new("فاهم يا فندم إن المبلغ كبير بالنسبة لحضرتك. لو تحب، نراجع استفسارك عن الرسوم مع المسؤول.",
                    "acknowledgement", "Price objection acknowledged; no discount policy established and no action claimed.", false, [], "local-policy")
                : new("فاهم يا فندم إن المبلغ كبير بالنسبة لحضرتك. ممكن تطلب من الإدارة مراجعة إمكانية خصم، لكن الخصم مش مؤكد قبل موافقتهم.",
                    "answer", "Price objection; approved policy allows requesting a discount review, never guarantees one.", false, [discountPolicy.Id], "local-policy");
        }

        // Named-day requests require staff/calendar review. Free text is not a confirmed appointment.
        if (text.Contains("الجمعه") && Has(text, "هجيل", "اجي", "ازياره", "ازور", "زياره", "موعد", "معاد", "المكتب"))
        {
            // Only these explicit current Fact formulations support stating Friday closure.
            // No inference from Playbook text, customer history, or the default booking schedule.
            var fact = context.Knowledge.FirstOrDefault(k => k.Kind == AiKnowledgeKind.Fact && k.ValidUntil > DateTime.UtcNow &&
                IntakeScript.Normalize(k.Content).Contains("المكتب") &&
                Has(IntakeScript.Normalize(k.Content), "والجمعه مغلق", "ومغلق يوم الجمعه"));
            return fact == null
                ? Local("موعد الزيارة محتاج مراجعة من الموظف قبل ما نأكد أي حجز يا فندم.", "handoff", "Friday visit requested without an explicit approved closure fact; review the actual office schedule.")
                : Local("المكتب مغلق يوم الجمعة يا فندم. نراجع مع الموظف يوم تاني مناسب للزيارة.", "handoff", "Approved Fact states Friday closure; no appointment created.", [fact.Id]);
        }
        // This is an information handoff, never rejection of the applicant or a hiring decision.
        if (text.Contains("السعوديه") && !context.Knowledge.Any(k => k.Kind == AiKnowledgeKind.Fact && k.ValidUntil > DateTime.UtcNow &&
            Has(IntakeScript.Normalize(k.Title + " " + k.Content), "السعوديه", "سعودي", "saudi")))
            return Local("استفسار حضرتك عن السعودية محتاج مراجعة من مسؤول الشركة قبل ما نأكد تفاصيل أي عرض.", "handoff", "Unsupported market request; do not infer that the company has no other-country vacancies.");
        var profession = IntakeScript.Normalize(context.Customer.Profession ?? "");
        var asksAvailability = Has(text, "متاح", "في شغل", "في وظيفه", "في فرصه", "في مكان", "موجود");
        if ((Has(text, "سواق", "سائق") || Has(profession, "سواق", "سائق")) && asksAvailability &&
            !context.Knowledge.Any(k => k.Kind == AiKnowledgeKind.Fact && k.ValidUntil > DateTime.UtcNow && Has(IntakeScript.Normalize(k.Title), "سواق", "سائق", "driver")))
        {
            var destination = context.DestinationCountry == "غير محدد" ? "البلد المناسبة" : context.DestinationCountry;
            return new($"مش عندي تأكيد حاليًا إن شغل سواق متاح في {destination}. لو مناسب لحضرتك شغل تاني، أقولك الوظائف المتاحة؟",
                "qualification", "Driving vacancy is not confirmed; answer the availability question and offer a supported alternative without stopping the conversation.",
                false, [], "local-policy");
        }
        // Route requests for individual matching to a person without deciding from age/nationality.
        // Questions about merely visiting or obtaining information remain ordinary enquiries.
        if (text.Contains("ينفع") && !Has(text, "اجي", "ازور", "زياره", "المكتب", "معاد", "موعد", "اعرف", "مواعيد", "المرتب", "الراتب", "بدفع"))
            return Local("مناسبة العرض لحضرتك محتاجة مراجعة من مسؤول التعاقدات يا فندم قبل ما نأكد أي فرصة.", "handoff", "Individual matching question routed to staff; no eligibility or hiring decision made.");
        return null;
    }

    private static bool Has(string text, params string[] values) => values.Any(text.Contains);
    private static AiDraftProposal Local(string reply, string intent, string note, Guid[]? facts = null)
        => new(reply, intent, note, true, facts ?? [], "local-policy");
}
