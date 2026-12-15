using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RecruitmentSaaS.Data;
using RecruitmentSaaS.Models.Entities;

namespace RecruitmentSaaS.Services;

public static class CountryRouting
{
    public const string FreeVisas = "تأشيرات حرة";
    public static readonly string[] Countries = ["سعودية", "عمان", "تركيا", "ارمينيا", FreeVisas];
    public static string? DisplayName(string? country) => country == "ارمينيا" ? "أرمينا" : country;
    internal static IQueryable<WhatsAppConversation> FilterInboxCountry(IQueryable<WhatsAppConversation> query, string? country) =>
        query.Where(c => ((c.Lead != null ? c.Lead.RoutedCountry ?? c.Lead.AdCountry : null) ?? c.AdCountry) == country);

    public static string Scope(string country) => "country:" + country;
    public static string TeamScope(Guid managerId, string country) => "teamc:" + managerId.ToString("N") + ":" + country;
    public static string? CountryOfScope(string? scope)
    {
        var country = scope?.StartsWith("country:") == true ? scope[8..]
            : TeamOfScope(scope) != null ? scope![39..] : null;
        return Countries.Contains(country) ? country : null;
    }
    public static Guid? TeamOfScope(string? scope) => scope?.StartsWith("teamc:") == true && scope.Length > 39 &&
        scope[38] == ':' && Guid.TryParseExact(scope.Substring(6, 32), "N", out var id) ? id : null;

    public static async Task<List<CountryRoutingRule>> RulesAsync(RecruitmentCrmContext db, Guid? managerId, CancellationToken ct = default) =>
        managerId == null ? await db.CountryRoutingRules.AsNoTracking().ToListAsync(ct)
        : await db.TeamCountryRoutingRules.AsNoTracking().Where(r => r.ManagerId == managerId)
            .Select(r => new CountryRoutingRule { Country = r.Country, Enabled = r.Enabled,
                MinAge = r.MinAge, MaxAge = r.MaxAge, FallbackCountry = r.FallbackCountry }).ToListAsync(ct);

    private static string Normalize(string text) => new(text.Normalize(NormalizationForm.FormD)
        .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && c != 'ـ')
        .Select(c => c is 'أ' or 'إ' or 'آ' ? 'ا' : c == 'ة' ? 'ه' : char.ToLowerInvariant(c)).ToArray());

    public static string? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var normalized = Normalize(text);
        // This ad category takes precedence even if the ad also names a country.
        if (Regex.IsMatch(normalized, @"(?<![\p{L}\p{N}])حره(?![\p{L}\p{N}])"))
            return FreeVisas;
        var aliases = new[] { new[] { "سعودية", "السعودية", "سعوديه", "السعوديه", "saudi", "ksa" },
            new[] { "عمان", "oman" }, new[] { "تركيا", "تركيه", "turkey", "turkiye", "türkiye" },
            new[] { "ارمينيا", "أرمينيا" } };
        var matches = Countries.Take(aliases.Length).Where((c, i) => aliases[i].Any(a => Regex.IsMatch(normalized,
            @"(?<![\p{L}\p{N}])" + Regex.Escape(Normalize(a)) + @"(?![\p{L}\p{N}])"))).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>The "لو السن خارج النطاق" choice in توزيع الليدز that sends the chat to the AI sales agent on its
    /// WhatsApp number instead of another country. Stored in FallbackCountry; it is never a routed country.</summary>
    public const string Ai = "ai";

    /// <summary>The ad's country is on, the age is outside its range, and its out-of-range choice is the AI.</summary>
    public static bool RoutesToAi(IEnumerable<CountryRoutingRule> rules, string? country, int? age)
    {
        var rule = rules.FirstOrDefault(r => r.Country == country && r.Enabled);
        return rule != null && age != null && (age < rule.MinAge || age > rule.MaxAge) && rule.FallbackCountry == Ai;
    }

    public static string? Destination(IEnumerable<CountryRoutingRule> rules, string country, int? age)
    {
        var rule = rules.FirstOrDefault(r => r.Country == country && r.Enabled);
        if (rule == null || age == null) return null;
        if (age >= rule.MinAge && age <= rule.MaxAge) return country;
        var fallback = rules.FirstOrDefault(r => r.Country == rule.FallbackCountry && r.Enabled);
        return fallback != null && age >= fallback.MinAge && age <= fallback.MaxAge ? fallback.Country : null;
    }

    internal static IQueryable<Lead> EligibleLeads(RecruitmentCrmContext db) =>
        db.Leads
                .Where(l => l.AdCountry == null || (l.TeamManagerId == null && db.CountryRoutingRules.Any(r =>
                    r.Enabled && r.Country == l.AdCountry && l.Age != null &&
                    ((l.Age >= r.MinAge && l.Age <= r.MaxAge) ||
                     ((l.Age < r.MinAge || l.Age > r.MaxAge) && db.CountryRoutingRules.Any(f =>
                         f.Country == r.FallbackCountry && f.Enabled && l.Age >= f.MinAge && l.Age <= f.MaxAge)))))
                    || (l.TeamManagerId != null && db.TeamCountryRoutingRules.Any(r =>
                        r.ManagerId == l.TeamManagerId && r.Enabled && r.Country == l.AdCountry && l.Age != null &&
                        ((l.Age >= r.MinAge && l.Age <= r.MaxAge) ||
                         ((l.Age < r.MinAge || l.Age > r.MaxAge) && db.TeamCountryRoutingRules.Any(f =>
                             f.ManagerId == l.TeamManagerId && f.Country == r.FallbackCountry && f.Enabled && l.Age >= f.MinAge && l.Age <= f.MaxAge))))));

    /// <summary>The customer never gave the age, so the age ranges can't choose: the ad's own country takes them when it is on.</summary>
    public static string? DestinationWithoutAge(IEnumerable<CountryRoutingRule> rules, string country) =>
        rules.Any(r => r.Country == country && r.Enabled) ? country : null;

    private static (IQueryable<User> Candidates, string Scope) RotationOf(RecruitmentCrmContext db, Guid? manager, string country) =>
        manager == null ? (db.Users, Scope(country))
        : (db.Users.Where(u => u.ManagerId == manager || u.TeamMemberships.Any(m => m.ManagerId == manager)), TeamScope(manager.Value, country));

    /// <summary>A lead without the age can go to this country now: the country is on and someone in its rotation takes leads.</summary>
    public static async Task<bool> TakesLeadsWithoutAgeAsync(RecruitmentCrmContext db, string country, Guid? manager, CancellationToken ct)
    {
        if (DestinationWithoutAge(await RulesAsync(db, manager, ct), country) == null) return false;
        var (candidates, scope) = RotationOf(db, manager, country);
        return (await LeadDistributor.RotationAsync(db, candidates, scope, ct)).Any(r => r.Share > 0);
    }

    public static async Task<Guid?> AssignAsync(RecruitmentCrmContext db, Lead lead, CancellationToken ct)
    {
        var rules = await RulesAsync(db, lead.TeamManagerId, ct);
        // Only the assistant's timeout sends a lead without the age here; EligibleLeads keeps them out of the automatic assigner.
        lead.RoutedCountry = lead.Age == null ? DestinationWithoutAge(rules, lead.AdCountry!) : Destination(rules, lead.AdCountry!, lead.Age);
        if (lead.RoutedCountry == null) return null;
        var (candidates, scope) = RotationOf(db, lead.TeamManagerId, lead.RoutedCountry);
        return await LeadDistributor.NextTeleSalesAsync(db, candidates, scope, ct);
    }
}
