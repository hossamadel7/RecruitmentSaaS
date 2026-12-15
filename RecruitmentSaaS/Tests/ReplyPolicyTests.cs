using Microsoft.EntityFrameworkCore;
using Moq;
using RecruitmentSaaS.Models.Entities;
using RecruitmentSaaS.Services;
using Xunit;

namespace RecruitmentSaaS.Tests;

public sealed partial class FoundationTests
{
    [Theory]
    [InlineData("مش مهتم، متبعتليش تاني", "stop")]
    [InlineData("مش مهتم وعايز أكلم موظف", "stop")]
    [InlineData("عايز أكلم موظف", "handoff")]
    [InlineData("هجيلكم الجمعة الساعة 10", "handoff")]
    [InlineData("عندكم السعودية؟", "handoff")]
    [InlineData("أنا سوداني ينفع؟", "handoff")]
    public async Task Restricted_requests_bypass_provider_and_remain_review_drafts_without_CRM_actions(string question, string intent)
    {
        var (s, _) = await TurkeySeedAsync(question); await using var db = fixture.Create();
        var provider = new Mock<IAiSalesDraftProvider>(MockBehavior.Strict);
        var draft = await Engine(db, s, provider.Object).GenerateAsync(s.Chat, s.Admin, 1, "routing:" + s.Chat, default);
        Assert.Equal(AiDraftStatus.ReviewRequired, draft.Status); Assert.Equal(intent, draft.Intent);
        Assert.True(draft.NeedsHuman); Assert.Equal("local-policy", draft.Model);
        Assert.DoesNotContain("أهلاً", draft.Reply);
        if (question.Contains("الجمعة")) Assert.Contains("مغلق يوم الجمعة", draft.Reply);
        provider.VerifyNoOtherCalls();
        Assert.False(await db.WhatsAppMessages.AnyAsync(m => m.ConversationId == s.Chat && m.Direction == (byte)MessageDirection.Outgoing));
        Assert.False(await db.AiOutboundIntents.AnyAsync(i => i.ConversationId == s.Chat));
        Assert.False(await db.AiOfficeBookings.AnyAsync(b => b.ConversationId == s.Chat));
        Assert.Null((await db.Leads.FindAsync(s.Lead))!.AppointmentDate);
    }
}

public sealed class ReplyPolicyTests
{
    [Theory]
    [InlineData("عُمان", 31, "عمان")]
    [InlineData("", 44, "عمان")]
    [InlineData(null, 45, "تركيا")]
    [InlineData("تركيا", 30, "عمان")]   // Turkey ad/form but under 45: Turkey won't take them, sell Oman
    [InlineData("عمان", 50, "تركيا")]
    public void Destination_follows_the_45_year_rule_before_any_stated_country(string? configured, byte age, string expected)
        => Assert.Equal(expected, AiSalesContextService.ResolveDestinationCountry(configured, age));

    [Theory]
    [InlineData("تركيا", null, "تركيا")]
    [InlineData(null, null, "غير محدد")]
    public void Without_an_age_the_stated_country_decides(string? configured, byte? age, string expected)
        => Assert.Equal(expected, AiSalesContextService.ResolveDestinationCountry(configured, age));

    [Theory]
    [InlineData((byte)45, null, false)]
    [InlineData((byte)44, null, true)]
    [InlineData((byte)41, null, true)]
    [InlineData((byte)40, null, false)]
    [InlineData((byte)25, null, false)]
    [InlineData((byte)25, "تركيا", true)]
    [InlineData((byte)20, "تركيا", true)]
    [InlineData((byte)19, "تركيا", false)]
    [InlineData((byte)19, null, false)]
    [InlineData((byte)30, "عمان", false)]
    public void Only_41_to_44_or_20_to_44_from_a_Turkey_ad_go_to_the_AI(byte age, string? adCountry, bool expected)
        => Assert.Equal(expected, AiSalesControlService.AiHandlesAge(age, adCountry));

    [Theory]
    [InlineData("ولو في عرض السعوديه المفروض اعرف العقد", true)]
    [InlineData("فيه شغل في أرمينيا؟", true)]
    [InlineData("عندكم تأشيرة حرة؟", true)]
    [InlineData("ينفع دبي او غيرها", true)]
    [InlineData("انا معايا مؤهل ادبي", false)]
    [InlineData("تركيا طالبه إيه", false)]
    [InlineData("عمان اي نظامها", false)]
    public void Other_markets_are_recognised_but_Turkey_and_Oman_stay_with_the_AI(string message, bool expected)
        => Assert.Equal(expected, AiSalesReplyPolicy.AsksAboutOtherMarket(IntakeScript.Normalize(message), "عمان"));

    [Theory]
    [InlineData("طيب المرتب كام والسكن", true)]
    [InlineData("التكلفه كام", true)]
    [InlineData("العنوان حضرتك", true)]
    [InlineData("اتقدم ازاي", true)]
    [InlineData("هروح المكتب إن شاء الله", true)]
    [InlineData("تمام", false)]
    [InlineData("شكرا", false)]
    public void Interest_is_recognised_from_salary_cost_address_or_coming(string message, bool expected)
        => Assert.Equal(expected, AiSalesControlService.ShowsInterest(IntakeScript.Normalize(message)));

    [Fact]
    public void A_question_about_another_country_hands_the_chat_to_sales()
    {
        var context = new AiSalesContext(new(null, 42, "نجار", null, null, "", 0),
            [new(Guid.NewGuid(), "customer", "Text", "طيب فيه شغل في السعودية؟", DateTime.UtcNow)], [], "ar-EG", DestinationCountry: "عمان");
        var reply = AiSalesReplyPolicy.Create(context)!;
        Assert.Equal("handoff", reply.Intent);
        Assert.True(reply.NeedsHuman);
    }

    [Fact]
    public void Destination_filter_keeps_only_neutral_and_matching_market_knowledge()
    {
        Assert.True(AiSalesContextService.MatchesDestination("عنوان المكتب ومواعيد الزيارة", "عمان"));
        Assert.True(AiSalesContextService.MatchesDestination("عُمان — الوظائف والرواتب", "عمان"));
        Assert.False(AiSalesContextService.MatchesDestination("تركيا — الراتب والسكن", "عمان"));
        Assert.False(AiSalesContextService.MatchesDestination("الخدمة في تركيا وعمان", "عمان"));
        Assert.True(AiSalesContextService.MatchesDestination("شغلنا في تركيا فقط، ومفيش عروض للسعودية حاليًا", "تركيا"));
        Assert.False(AiSalesContextService.MatchesDestination("عروض السعودية والرواتب", "تركيا"));
        Assert.False(AiSalesContextService.MatchesDestination("أرمينيا — الوظائف", "عمان"));
    }

    [Fact]
    public void Prompt_is_destination_bound_and_forbids_customer_names_and_generic_dodging()
    {
        Assert.Contains("DestinationCountry is the ONLY offer market", OpenAiSalesDraftProvider.Instructions);
        Assert.Contains("Never address the customer by a personal name", OpenAiSalesDraftProvider.Instructions);
        Assert.Contains("Do not dodge it with a generic question", OpenAiSalesDraftProvider.Instructions);
        Assert.DoesNotContain("Turkey-only is the assistant's current scope", OpenAiSalesDraftProvider.Instructions);
    }

    [Theory]
    [InlineData("في مكان ولا")]
    [InlineData("متاح شغل سواق؟")]
    public void Driver_availability_followups_answer_directly_without_stopping_the_sales_conversation(string question)
    {
        var context = new AiSalesContext(new(null, 37, "سواق", null, null, "", 0),
            [new(Guid.NewGuid(), "customer", "Text", question, DateTime.UtcNow)], [], DestinationCountry: "عمان");
        var reply = AiSalesReplyPolicy.Create(context)!;
        Assert.Equal("qualification", reply.Intent);
        Assert.False(reply.NeedsHuman);
        Assert.Contains("مش عندي تأكيد", reply.Reply);
        Assert.Contains("عمان", reply.Reply);
        Assert.Contains("شغل تاني", reply.Reply);
    }

    private static AiSalesContext Followup(string question, AiContextFact[]? facts = null) => new(
        new(null, null, null, null, null, "", 0),
        [new(Guid.NewGuid(), "customer", "Text", "حابب أجي السبت", DateTime.UtcNow.AddMinutes(-2)),
         new(Guid.NewGuid(), "staff_or_script", "Text", "الرسوم 35000 جنيه في مصر", DateTime.UtcNow.AddMinutes(-1)),
         new(Guid.NewGuid(), "customer", "Text", question, DateTime.UtcNow)], facts ?? []);

    [Theory]
    [InlineData("هفكر")]
    [InlineData("هفكر وأرد عليك")]
    [InlineData("محتاج وقت أفكر")]
    public void Thinking_gets_short_acknowledgement_without_offer_or_invitation(string text)
    {
        var reply = AiSalesReplyPolicy.Create(Followup(text))!;
        Assert.Equal("acknowledgement", reply.Intent);
        Assert.False(reply.NeedsHuman);
        Assert.Empty(reply.SourceIds);
        Assert.Contains("خد وقتك", reply.Reply);
        Assert.DoesNotContain("المكتب", reply.Reply);
        Assert.DoesNotContain("650", reply.Reply);
    }

    [Theory]
    [InlineData("هفكر بس السكن عليكم؟")]
    [InlineData("مش غالي، بس هدفع امتى؟")]
    [InlineData("المرتب كام؟")]
    public void Mixed_questions_are_not_swallowed_by_acknowledgement(string text)
        => Assert.Null(AiSalesReplyPolicy.Create(Followup(text)));

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(0, true, false)]
    public void Price_objection_uses_only_current_fact_discount_policy(int kind, bool expired, bool supported)
    {
        var fact = new AiContextFact(Guid.NewGuid(), 1, (AiKnowledgeKind)kind, "رسوم",
            "الخصم يمكن طلبه من الإدارة، ولا تؤكد خصمًا قبل اعتماده.", DateTime.UtcNow.AddDays(expired ? -1 : 1));
        var reply = AiSalesReplyPolicy.Create(Followup("بس 35000 كتير أوي", [fact]))!;
        Assert.False(reply.NeedsHuman);
        Assert.DoesNotContain("650", reply.Reply);
        Assert.DoesNotContain("السبت", reply.Reply);
        Assert.Equal(supported ? new[] { fact.Id } : [], reply.SourceIds);
        Assert.Equal(supported, reply.Reply.Contains("الخصم مش مؤكد"));
    }

    [Theory]
    [InlineData(0, false, "المكتب مفتوح الخميس، والجمعة مغلق.", true)]
    [InlineData(1, false, "المكتب مفتوح الخميس، والجمعة مغلق.", false)]
    [InlineData(0, true, "المكتب مفتوح الخميس، والجمعة مغلق.", false)]
    [InlineData(0, false, "المكتب ليس مغلق يوم الجمعة.", false)]
    [InlineData(0, false, "المكتب يوم الجمعة غير مغلق.", false)]
    public void Friday_closure_requires_explicit_unexpired_fact_and_otherwise_requests_review(int kind, bool expired, string content, bool supported)
    {
        var fact = new AiContextFact(Guid.NewGuid(), 1, (AiKnowledgeKind)kind, "المكتب", content, DateTime.UtcNow.AddDays(expired ? -1 : 1));
        var context = new AiSalesContext(new(null, null, null, null, null, "", 0),
            [new(Guid.NewGuid(), "customer", "Text", "هجيلكم الجمعة", DateTime.UtcNow)], [fact]);
        var reply = AiSalesReplyPolicy.Create(context)!;
        Assert.True(reply.NeedsHuman); Assert.Equal("handoff", reply.Intent);
        Assert.Equal(supported, reply.Reply.Contains("مغلق يوم الجمعة"));
        Assert.Equal(supported ? new[] { fact.Id } : [], reply.SourceIds);
    }

    [Fact]
    public void Prior_customer_or_staff_text_does_not_trigger_local_policy_for_new_salary_question()
    {
        var context = new AiSalesContext(new(null, null, null, null, null, "", 0),
            [new(Guid.NewGuid(), "customer", "Text", "مش مهتم", DateTime.UtcNow.AddMinutes(-2)),
             new(Guid.NewGuid(), "staff_or_script", "Text", "المكتب مغلق يوم الجمعة", DateTime.UtcNow.AddMinutes(-1)),
             new(Guid.NewGuid(), "customer", "Text", "المرتب كام؟", DateTime.UtcNow)], []);
        Assert.Null(AiSalesReplyPolicy.Create(context));
        Assert.Null(AiSalesReplyPolicy.Create(context with { RecentMessages = context.RecentMessages[..2] }));
    }
}
