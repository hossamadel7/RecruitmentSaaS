using RecruitmentSaaS.Models.Entities;

namespace RecruitmentSaaS.Services;

/// <summary>
/// Bounded, deterministic help for job-availability questions during scripted intake.
/// Examples are emitted only when their wording is present in a current approved Fact.
/// </summary>
public static class IntakeJobAvailability
{
    public sealed record Country(string Key, string DisplayName, string[] Aliases, string[] TitleTerms);
    public sealed record Fact(string Title, string Content);

    private static readonly Country[] Countries =
    {
        new("saudi", "السعودية",
            ["السعوديه", "السعودية", "سعوديه", "سعودية", "so3odeya", "so3odia", "saudi", "saudia", "ksa"],
            ["السعوديه", "السعودية"]),
        new("oman", "عُمان",
            ["سلطنه عمان", "سلطنة عمان", "عمان", "3oman", "oman"],
            ["عمان"]),
        new("turkey", "تركيا",
            ["تركيا", "torkia", "turkey", "turkiye"],
            ["تركيا"]),
        new("armenia", "أرمينيا",
            ["ارمينيا", "أرمينيا", "armenia"],
            ["ارمينيا", "أرمينيا"])
    };

    private sealed record Example(string Label, string[] Evidence);
    private static readonly Example[] Examples =
    {
        new("مندوبين توصيل", ["مندوب توصيل", "دليفري"]),
        new("صنايعية معمار", ["صنايعيه معمار", "صنايعية معمار"]),
        new("عمال معمار", ["عمال معمار"]),
        new("شيفات", ["شيفات", "شيف"]),
        new("ويتر", ["ويتر"]),
        new("عمال نظافة مطاعم", ["عمال نظافه بالمطاعم", "عمال نظافة بالمطاعم"]),
        new("عمال مصانع أسماك", ["عمال مصانع الاسماك", "عمال مصانع الأسماك"]),
        new("مزارع", ["مزارع"]),
        new("عمال مصانع وإنتاج", ["مصانع", "انتاج", "إنتاج"]),
        new("تعبئة وتغليف", ["تعبئه وتغليف", "تعبئة وتغليف"]),
        new("عمال نظافة", ["نظافه", "نظافة"]),
        new("لحامين", ["لحام"]),
        new("كهربائيين", ["كهرباء", "كهربائي"]),
        new("سباكين", ["سباكه", "سباكة", "سباك"]),
        new("نجارين", ["نجاره", "نجارة", "نجار"]),
        new("حدادين", ["حداده", "حدادة", "حداد"]),
        new("عمال تشطيبات", ["تشطيبات"]),
        new("عمال زراعة", ["زراعه", "زراعة", "جمع محاصيل"]),
        new("ميكانيكية سيارات", ["ميكانيكي سيارات"]),
        new("نقاشين", ["نقاش"]),
        new("مبلطين", ["مبلط", "سيراميك"])
    };

    private static readonly string[] ArabicAvailabilityPhrases =
    {
        "المهن المتاح", "المهن المتوفر", "ايه المهن", "اي المهن",
        "الوظائف المتاح", "الوظائف المتوفر", "الوظايف المتاح", "الوظايف المتوفر",
        "ايه الوظائف", "اي الوظائف", "ايه الوظايف", "اي الوظايف",
        "الشغل المتاح", "الشغل المتوفر", "ايه الشغل", "اي شغل", "في شغل ايه", "فيه شغل ايه",
        "فرص العمل المتاح", "فرص العمل المتوفر"
    };

    public static bool IsAvailabilityQuestion(string? text)
    {
        var normalized = IntakeScript.Normalize(text);
        if (ArabicAvailabilityPhrases.Any(p => normalized.Contains(IntakeScript.Normalize(p)))) return true;

        // Common Egyptian Arabizi: "ehh el mehan el htwafra fel so3odeya".
        var latin = new string(normalized.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        var asksAboutJobs = latin.Contains("mehan") || latin.Contains("wazayef") || latin.Contains("waza2ef")
            || latin.Contains("shoghl") || latin.Contains("sho8l") || latin.Contains("jobs");
        var asksWhatIsAvailable = latin.Contains("eh") || latin.Contains("twaf") || latin.Contains("motah")
            || latin.Contains("metah") || latin.Contains("available");
        return asksAboutJobs && asksWhatIsAvailable;
    }

    public static Country? DetectCountry(string? text)
    {
        var normalized = IntakeScript.Normalize(text);
        return Countries.FirstOrDefault(country => country.Aliases.Any(alias =>
            normalized.Contains(IntakeScript.Normalize(alias), StringComparison.Ordinal)));
    }

    public static string CreateSummary(Country? country, IEnumerable<Fact> facts)
    {
        var selected = facts.Where(f => country == null || country.TitleTerms.Any(term =>
            IntakeScript.Normalize(f.Title).Contains(IntakeScript.Normalize(term), StringComparison.Ordinal))).ToArray();
        var evidence = IntakeScript.Normalize(string.Join(" ", selected.Select(f => f.Content)));
        var examples = Examples.Where(example => example.Evidence.Any(term =>
                evidence.Contains(IntakeScript.Normalize(term), StringComparison.Ordinal)))
            .Select(example => example.Label).Distinct().Take(6).ToArray();

        if (examples.Length == 0)
            return country == null
                ? "الوظائف المتاحة بتختلف حسب البلد والعقود الحالية يا فندم."
                : $"مفيش عندي قائمة مؤكدة حاليًا للوظائف المتاحة في {country.DisplayName} يا فندم.";

        if (examples.Length == 1)
            return country == null
                ? $"من الوظائف المتاحة حاليًا: {examples[0]}."
                : $"المتاح المعتمد حاليًا في {country.DisplayName}: {examples[0]}.";

        var where = country == null ? "حسب البلد" : $"في {country.DisplayName}";
        return $"فيه وظائف في مجالات مختلفة {where}، زي: {JoinExamples(examples)}.";
    }

    private static string JoinExamples(string[] values) => values.Length switch
    {
        0 => "",
        1 => values[0],
        2 => values[0] + " و" + values[1],
        _ => string.Join("، ", values[..^1]) + "، و" + values[^1]
    };
}
