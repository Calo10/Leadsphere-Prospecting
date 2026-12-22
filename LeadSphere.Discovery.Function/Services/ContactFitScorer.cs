using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LeadSphere.Discovery.Function.Services;

/// <summary>Seniority levels used by the Contact Fit Score rubric.</summary>
public enum ContactSeniority { Executive, Director, Manager, Individual }

public sealed record TargetRole(string Label, IReadOnlyList<string> Keywords, int Weight);

/// <summary>Target buying-committee roles for one search (derived from the ICP). <see cref="Departments"/> are department keys.</summary>
public sealed record RoleProfile(IReadOnlyList<TargetRole> Roles, IReadOnlyList<string> Departments)
{
    public static RoleProfile Default(string? icpText)
    {
        var text = ContactFitScorer.Normalize(icpText ?? string.Empty);
        bool Has(params string[] keys) => keys.Any(k => ContactFitScorer.HasKey(text, k));
        var roles = new List<TargetRole>
        {
            new("CEO / Founder / Owner", ["ceo", "chief executive", "founder", "co founder", "cofounder", "owner", "president", "managing director", "director general", "gerente general", "fundador", "propietario", "presidente"], 70),
        };
        var departments = new List<string> { "executive" };

        if (Has("software", "engineering", "development", "developer", "it", "outsourc*", "nearshore", "cloud", "devops", "data", "ai", "technology", "tecnolog*", "desarrollo", "sistemas", "ingenier*", "saas", "cyber*", "infrastructure"))
        {
            roles.Add(new("CTO / CIO / Technology leadership", ["cto", "cio", "chief technology", "chief information", "vp of engineering", "vp engineering", "vice president of engineering", "head of engineering", "director of engineering", "head of technology", "it director", "director of technology", "director de tecnologia", "director de ti", "gerente de ti", "gerente de tecnologia", "head of it", "head of software", "head of product"], 100));
            roles.Add(new("Procurement / Vendor management", ["procurement", "purchasing", "sourcing", "vendor", "compras", "adquisiciones", "abastecimiento"], 80));
            departments.AddRange(["engineering", "procurement"]);
        }
        if (Has("sales", "revenue", "lead generation", "crm", "ventas", "comercial", "business development"))
        {
            roles.Add(new("Sales / Revenue leadership", ["cro", "chief revenue", "vp of sales", "vp sales", "head of sales", "sales director", "director of sales", "chief commercial", "director comercial", "gerente comercial", "gerente de ventas", "business development"], 100));
            departments.Add("sales");
        }
        if (Has("marketing", "brand", "advertising", "seo", "content", "mercadeo", "publicidad"))
        {
            roles.Add(new("Marketing leadership", ["cmo", "chief marketing", "vp of marketing", "head of marketing", "marketing director", "director of marketing", "director de marketing", "gerente de marketing", "head of growth"], 100));
            departments.Add("marketing");
        }
        if (Has("hr", "recruiting", "recruitment", "talent", "staffing", "hiring", "people operations", "recursos humanos", "reclutamiento"))
        {
            roles.Add(new("HR / Talent leadership", ["chro", "chief people", "head of hr", "head of people", "head of talent", "hr director", "director of hr", "talent acquisition", "recursos humanos", "gerente de rrhh"], 100));
            departments.Add("hr");
        }
        if (Has("finance", "accounting", "fintech", "bank", "banking", "payments", "finanzas", "contab*"))
        {
            roles.Add(new("Finance leadership", ["cfo", "chief financial", "vp of finance", "head of finance", "finance director", "director financiero", "controller"], 90));
            departments.Add("finance");
        }
        if (Has("operations", "logistics", "supply chain", "manufacturing", "operaciones", "logistica"))
        {
            roles.Add(new("Operations leadership", ["coo", "chief operating", "head of operations", "operations director", "director de operaciones", "vp of operations"], 90));
            departments.Add("operations");
        }
        return new RoleProfile(roles, departments.Distinct().ToList());
    }
}

public sealed record ContactFitResult(int Score, string Reason, ContactSeniority Seniority, string Department);

/// <summary>
/// Contact Fit Score (0-100): a documented rubric, not a model guess. It scores how relevant the PERSON is to the search objective and is kept
/// separate from the Company Fit Score and from data confidence.
/// <list type="bullet">
/// <item>Title relevance to the target buying-committee roles of the ICP: 0-40</item>
/// <item>Decision authority (seniority): 0-25</item>
/// <item>Department alignment with the ICP: 0-15</item>
/// <item>Company ICP alignment (the company's own fit): 0-15</item>
/// <item>Buying signal on the company, when the person's role is relevant: 0-5</item>
/// </list>
/// </summary>
public static class ContactFitScorer
{
    /// <summary>Lower-case, accent-free text with single spaces and a space at both ends, so keywords match on word boundaries.</summary>
    public static string Normalize(string value)
    {
        var decomposed = StripSurrogates(value).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        return " " + Regex.Replace(sb.ToString(), @"\s+", " ").Trim() + " ";
    }

    /// <summary>Scraped or model text can carry lone surrogates, which make string.Normalize throw: they become spaces.</summary>
    internal static string StripSurrogates(string value)
    {
        if (!value.Any(char.IsSurrogate)) return value;
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1])) { chars[i] = ' '; chars[i + 1] = ' '; i++; }
            else if (char.IsSurrogate(chars[i])) chars[i] = ' ';
        }
        return new string(chars);
    }

    /// <summary>Whole-word keyword match on normalized text; a trailing '*' makes it a prefix match.</summary>
    public static bool HasKey(string normalized, string key) =>
        key.EndsWith('*') ? normalized.Contains(" " + key[..^1], StringComparison.Ordinal) : normalized.Contains(" " + key + " ", StringComparison.Ordinal);

    private static readonly string[] ExecutiveKeys = ["ceo", "cto", "cio", "cfo", "coo", "cmo", "cro", "chro", "chief", "founder", "co founder", "cofounder", "owner", "president", "managing director", "director general", "gerente general", "fundador", "propietario", "presidente", "partner", "socio"];
    private static readonly string[] DirectorKeys = ["vp", "svp", "evp", "vice president", "vicepresidente", "head of", "director", "directora", "jefe de", "jefa de"];
    private static readonly string[] ManagerKeys = ["manager", "gerente", "lead", "responsable", "coordinador", "coordinadora", "supervisor"];

    public static ContactSeniority SeniorityOf(string? title)
    {
        var t = Normalize(title ?? string.Empty);
        if (ExecutiveKeys.Any(k => HasKey(t, k))) return ContactSeniority.Executive;
        if (DirectorKeys.Any(k => HasKey(t, k))) return ContactSeniority.Director;
        if (ManagerKeys.Any(k => HasKey(t, k))) return ContactSeniority.Manager;
        return ContactSeniority.Individual;
    }

    private static readonly (string Department, string[] Keys)[] DepartmentKeys =
    [
        ("engineering", ["engineer*", "technology", "technical", "it", "software", "development", "developer*", "devops", "infrastructure", "data", "cto", "cio", "tecnolog*", "desarrollo", "sistemas", "ingenier*", "product", "producto", "architect*"]),
        ("procurement", ["procurement", "purchasing", "sourcing", "vendor", "compras", "adquisiciones", "abastecimiento"]),
        ("sales", ["sales", "revenue", "business development", "commercial", "cro", "ventas", "comercial", "partnerships"]),
        ("marketing", ["marketing", "brand", "growth", "communications", "cmo", "mercadeo", "comunicacion*"]),
        ("hr", ["human resources", "hr", "people", "talent", "recruit*", "chro", "recursos humanos", "rrhh", "reclutamiento"]),
        ("finance", ["finance", "financial", "accounting", "controller", "cfo", "finanzas", "contab*", "tesorer*"]),
        ("operations", ["operations", "operating", "coo", "logistic*", "supply chain", "operaciones", "logistica"]),
        ("legal", ["legal", "counsel", "compliance", "juridic*"]),
        ("executive", ["ceo", "chief executive", "founder", "co founder", "cofounder", "owner", "president", "managing director", "director general", "gerente general", "fundador", "presidente", "propietario"]),
    ];

    public static string DepartmentOf(string? title)
    {
        var t = Normalize(title ?? string.Empty);
        foreach (var (department, keys) in DepartmentKeys)
            if (keys.Any(k => HasKey(t, k)))
                return department;
        return "other";
    }

    public static ContactFitResult Score(string? jobTitle, RoleProfile profile, double? companyFit01, bool companyHasBuySignal)
    {
        var title = Normalize(jobTitle ?? string.Empty);
        var seniority = SeniorityOf(jobTitle);
        var department = DepartmentOf(jobTitle);

        // 1) Title relevance: best matching target role, scaled by that role's weight (0-100) to 0-40.
        TargetRole? best = null;
        foreach (var role in profile.Roles)
            if (role.Keywords.Any(k => HasKey(title, k)) && (best is null || role.Weight > best.Weight))
                best = role;
        var titlePoints = best is null ? 0 : (int)Math.Round(40 * best.Weight / 100.0);

        // 2) Decision authority.
        var authority = seniority switch { ContactSeniority.Executive => 25, ContactSeniority.Director => 20, ContactSeniority.Manager => 12, _ => 4 };

        // 3) Department alignment.
        var deptPoints = profile.Departments.Contains(department) ? 15 : 0;

        // 4) Company ICP alignment.
        var companyPoints = (int)Math.Round(Math.Clamp(companyFit01 ?? 0, 0, 1) * 15);

        // 5) Buying signal, only when the person's role is relevant to the objective.
        var signal = companyHasBuySignal && (best is not null || deptPoints > 0) ? 5 : 0;

        var total = Math.Clamp(titlePoints + authority + deptPoints + companyPoints + signal, 0, 100);
        var parts = new List<string>
        {
            best is not null ? $"title matches target role \"{best.Label}\"" : "title is not a target role for this search",
            seniority switch { ContactSeniority.Executive => "executive decision-maker", ContactSeniority.Director => "director-level", ContactSeniority.Manager => "manager-level", _ => "individual contributor" },
        };
        if (deptPoints > 0) parts.Add($"{department} department matches the ICP");
        if (companyFit01 is { } cf) parts.Add($"company fit {Math.Round(cf * 100)}%");
        if (signal > 0) parts.Add("company shows a buying signal");
        return new ContactFitResult(total, string.Join("; ", parts), seniority, department);
    }
}
