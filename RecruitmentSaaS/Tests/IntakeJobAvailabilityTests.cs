using RecruitmentSaaS.Services;
using Xunit;

namespace RecruitmentSaaS.Tests;

public sealed class IntakeJobAvailabilityTests
{
    [Theory]
    [InlineData("عايز أعرف إيه المهن المتوفرة في السعودية؟")]
    [InlineData("طب وإيه الشغل المتاح؟")]
    [InlineData("3ayez a3rf ehh el mehan el htwafra fel so3odeya")]
    [InlineData("eh el wazayef el motaha fe saudi")]
    public void Availability_questions_are_detected_in_arabic_and_arabizi(string text)
    {
        Assert.True(IntakeJobAvailability.IsAvailabilityQuestion(text));
        Assert.True(IntakeScript.IsQuestion(IntakeScript.Normalize(text)));
        Assert.Null(IntakeScript.Extract(text, IntakeSlot.Job, true).Job);
    }

    [Theory]
    [InlineData("أنا شغال نجار")]
    [InlineData("مهنتي لحام")]
    [InlineData("عايز اشتغل سواق")]
    public void A_stated_profession_is_not_treated_as_an_availability_question(string text)
        => Assert.False(IntakeJobAvailability.IsAvailabilityQuestion(text));

    [Fact]
    public void Saudi_summary_uses_only_supported_delivery_example()
    {
        var country = IntakeJobAvailability.DetectCountry("el so3odeya");
        var reply = IntakeJobAvailability.CreateSummary(country,
        [
            new("السعودية — دليفري", "مندوب توصيل لشركات كيتا وهنجرستيشن."),
            new("تركيا — الوظائف المتاحة", "لحام وكهرباء وسباكة ونجارة.")
        ]);

        Assert.Contains("السعودية", reply);
        Assert.Contains("مندوبين توصيل", reply);
        Assert.DoesNotContain("لحامين", reply);
        Assert.DoesNotContain("كهربائيين", reply);
    }

    [Fact]
    public void Oman_summary_lists_only_examples_present_in_the_fact()
    {
        var country = IntakeJobAvailability.DetectCountry("عمان");
        var reply = IntakeJobAvailability.CreateSummary(country,
        [
            new("عُمان — الوظائف والرواتب", "صنايعية معمار، عمال معمار، شيفات، ويتر، وعمال نظافة بالمطاعم.")
        ]);

        Assert.Contains("عُمان", reply);
        Assert.Contains("صنايعية معمار", reply);
        Assert.Contains("شيفات", reply);
        Assert.DoesNotContain("مندوبين توصيل", reply);
    }

    [Fact]
    public void Missing_country_fact_never_invents_examples()
    {
        var country = IntakeJobAvailability.DetectCountry("السعودية");
        var reply = IntakeJobAvailability.CreateSummary(country,
        [
            new("تركيا — الوظائف المتاحة", "لحام وكهرباء وسباكة ونجارة.")
        ]);

        Assert.Contains("مفيش عندي قائمة مؤكدة", reply);
        Assert.DoesNotContain("لحامين", reply);
    }
}
