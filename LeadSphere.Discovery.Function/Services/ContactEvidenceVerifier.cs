using System.Text.RegularExpressions;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;

namespace LeadSphere.Discovery.Function.Services;

/// <summary>A person as proposed by the model from the fetched pages. Nothing here is trusted until it passes <see cref="ContactEvidenceVerifier"/>.</summary>
public sealed class ProposedContact
{
    public string? FullName { get; set; }
    public string? JobTitle { get; set; }
    public string? Location { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? LinkedInUrl { get; set; }
    public string? EvidenceQuote { get; set; }
}

public sealed record VerifiedContact(
    string FullName,
    string JobTitle,
    string? Location,
    string? Email,
    string? Phone,
    string? LinkedInUrl,
    string Evidence,
    string SourceUrl,
    bool OnTeamPage);

/// <summary>
/// Deterministic anti-fabrication check. The model only proposes; a contact (or any single field of it) survives only if the fetched text of the
/// company's own pages supports it. Names and titles must appear in the text close to each other; emails, phones and LinkedIn profiles must be
/// present in the fetched pages AND be attributable to that person. Nothing is ever inferred from patterns.
/// </summary>
public static class ContactEvidenceVerifier
{
    private const int Window = 220;
    private static readonly string[] GenericPhoneWords = [" contact ", " call us ", " main ", " office ", " headquarters ", " reception ", " general ", " contacto ", " oficina ", " central ", " llamanos ", " switchboard ", " info@"];

    public static VerifiedContact? Verify(ProposedContact proposed, CompanyEvidence evidence)
    {
        var fullName = Clean(proposed.FullName);
        var title = Clean(proposed.JobTitle);
        if (fullName is null || title is null || evidence.IsEmpty) return null;

        var nameTokens = ContactFitScorer.Normalize(fullName).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (nameTokens.Length < 2 || nameTokens.Any(t => t.Length < 2) || nameTokens.Length > 6) return null;
        if (LooksLikeNonPerson(fullName)) return null;

        var titleTokens = SignificantTokens(title);
        if (titleTokens.Count == 0) return null;

        foreach (var page in evidence.Pages)
        {
            var (norm, map) = NormalizeWithMap(page.Text);
            var nameNorm = string.Join(' ', nameTokens);
            foreach (var at in AllIndexes(norm, nameNorm))
            {
                var from = Math.Max(0, at - Window);
                var to = Math.Min(norm.Length, at + nameNorm.Length + Window);
                var around = norm[from..to];
                // The title (all its significant words) must sit next to the name in the same page.
                if (!titleTokens.All(t => around.Contains(t, StringComparison.Ordinal))) continue;

                // Quote = the name plus what follows it up to the title (small margin), not the whole neighbourhood.
                var quoteTo = Math.Min(norm.Length, at + nameNorm.Length + Math.Min(Window, title.Length + 70));
                var rawFrom = map[Math.Max(0, at - 25)];
                var rawTo = map[Math.Min(map.Length - 1, quoteTo - 1)] + 1;
                var raw = page.Text[rawFrom..Math.Min(page.Text.Length, rawTo)];
                var quote = Regex.Replace(raw, @"\s+", " ").Trim();
                if (quote.Length > 300) quote = quote[..300];

                var email = VerifyEmail(proposed.Email, nameTokens, evidence);
                var phone = VerifyPhone(proposed.Phone, norm[at..Math.Min(norm.Length, at + nameNorm.Length + 140)]);
                var linkedIn = VerifyLinkedIn(proposed.LinkedInUrl, nameTokens, evidence);
                var location = VerifyLocation(proposed.Location, around);
                var onTeamPage = Regex.IsMatch(page.Url, "team|leadership|management|people|staff|equipo|liderazgo|directiv|about|nosotros|quienes", RegexOptions.IgnoreCase);
                return new VerifiedContact(fullName, title, location, email, phone, linkedIn, quote, page.Url, onTeamPage);
            }
        }
        return null;
    }

    private static string? VerifyEmail(string? email, string[] nameTokens, CompanyEvidence evidence)
    {
        email = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || !evidence.Emails.Contains(email) || GenericEmailFilter.IsGeneric(email)) return null;
        var parts = email.Split('@');
        if (parts.Length != 2) return null;
        var domain = parts[1];
        if (!(domain == evidence.Domain || domain.EndsWith("." + evidence.Domain, StringComparison.Ordinal) || evidence.Domain.EndsWith("." + domain, StringComparison.Ordinal))) return null;
        var local = ContactFitScorer.Normalize(parts[0].Replace('.', ' ').Replace('_', ' ').Replace('-', ' ')).Trim();
        // first.last@, flast@, last@ ... : the local part must carry the person's own name.
        var last = nameTokens[^1];
        var nameInLocal = nameTokens.Any(t => t.Length >= 3 && local.Replace(" ", "").Contains(t, StringComparison.Ordinal))
            || (local.Replace(" ", "").StartsWith(nameTokens[0][0].ToString(), StringComparison.Ordinal) && last.Length >= 3 && local.Replace(" ", "").Contains(last, StringComparison.Ordinal));
        return nameInLocal ? email : null;
    }

    private static string? VerifyPhone(string? phone, string cardNorm)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.Length is < 8 or > 15) return null;
        // Only a number printed in the person's own card (right after the name) is theirs; a number above or elsewhere is the company's switchboard.
        // The card ends where generic company wording starts ("Contact us", "Main office", ...): what follows is the company's line.
        var end = GenericPhoneWords.Select(w => cardNorm.IndexOf(w, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(cardNorm.Length).Min();
        var cardDigits = new string(cardNorm[..end].Where(char.IsDigit).ToArray());
        return cardDigits.Contains(digits, StringComparison.Ordinal) ? phone.Trim() : null;
    }

    private static string? VerifyLinkedIn(string? url, string[] nameTokens, CompanyEvidence evidence)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var normalized = LinkedInContactUrl.NormalizePersonal(url);
        if (normalized is null) return null;
        var link = evidence.LinkedIn.FirstOrDefault(l => string.Equals(l.Url, normalized, StringComparison.OrdinalIgnoreCase));
        if (link is null) return null;
        var anchor = ContactFitScorer.Normalize(link.AnchorName ?? string.Empty);
        var slug = ContactFitScorer.Normalize(normalized[(normalized.LastIndexOf('/') + 1)..].Replace('-', ' '));
        var matches = nameTokens.Count(t => t.Length >= 3 && (anchor.Contains(" " + t + " ", StringComparison.Ordinal) || slug.Contains(t, StringComparison.Ordinal)));
        return matches >= 1 ? normalized : null;
    }

    private static string? VerifyLocation(string? location, string aroundNorm)
    {
        var loc = Clean(location);
        if (loc is null) return null;
        var tokens = SignificantTokens(loc);
        return tokens.Count > 0 && tokens.All(t => aroundNorm.Contains(t, StringComparison.Ordinal)) ? loc : null;
    }

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal) { "of", "the", "and", "for", "at", "de", "del", "la", "el", "y", "en", "&", "a", "in" };

    private static List<string> SignificantTokens(string value) =>
        ContactFitScorer.Normalize(value).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length > 1 && !Stop.Contains(t)).ToList();

    private static string? Clean(string? value)
    {
        var v = Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();
        return v.Length is 0 or > 160 ? null : v;
    }

    private static bool LooksLikeNonPerson(string name)
    {
        var n = ContactFitScorer.Normalize(name);
        return new[] { "team", "equipo", "company", "inc", "llc", "ltd", "group", "department", "staff", "admin", "contact", "support" }.Any(w => n.Contains(" " + w + " ", StringComparison.Ordinal));
    }

    /// <summary>Normalizes <paramref name="raw"/> (lower-case, no accents, single spaces) keeping, for every normalized character, its index in the raw text.</summary>
    public static (string Normalized, int[] Map) NormalizeWithMap(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        var map = new List<int>(raw.Length);
        var lastSpace = true;
        for (var i = 0; i < raw.Length; i++)
        {
            // Surrogate halves (emoji, broken scraped text) cannot be normalized on their own: they act as separators.
            var decomposed = char.IsSurrogate(raw[i]) ? " " : raw[i].ToString().Normalize(System.Text.NormalizationForm.FormD);
            foreach (var c in decomposed)
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(c) || c == '@' || c == '+')
                {
                    sb.Append(char.ToLowerInvariant(c));
                    map.Add(i);
                    lastSpace = false;
                }
                else if (!lastSpace)
                {
                    sb.Append(' ');
                    map.Add(i);
                    lastSpace = true;
                }
            }
        }
        if (map.Count == 0) map.Add(0);
        return (sb.ToString(), map.ToArray());
    }

    private static IEnumerable<int> AllIndexes(string haystack, string needle)
    {
        var from = 0;
        while (from < haystack.Length)
        {
            var i = haystack.IndexOf(needle, from, StringComparison.Ordinal);
            if (i < 0) yield break;
            var beforeOk = i == 0 || haystack[i - 1] == ' ';
            var afterIdx = i + needle.Length;
            var afterOk = afterIdx >= haystack.Length || haystack[afterIdx] == ' ';
            if (beforeOk && afterOk) yield return i;
            from = i + 1;
        }
    }
}
