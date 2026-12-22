using System.Text.RegularExpressions;

namespace LeadSphere.Discovery.Function.Services;

/// <summary>
/// A company email pattern that was OBSERVED, never assumed: it is learned only from addresses a company published for an identified person
/// (full name found next to the address on the company's own page). Example: jane.doe@acme.com published for "Jane Doe" => pattern first.last.
/// </summary>
public sealed record EmailPattern(string Name, string ExampleEmail, int Support);

/// <summary>
/// Produces at most ONE probable address per person, only when (1) the person's identity was verified against the company's pages and (2) the
/// company has a published, unambiguous pattern. The result is an inference: it is never stored as the contact's email and never used for outreach.
/// An MX record proves only that the domain receives mail, not that the mailbox exists.
/// </summary>
public static class EmailPatternInference
{
    private static readonly (string Name, Func<string, string, string> Build)[] Patterns =
    [
        ("first.last", (f, l) => $"{f}.{l}"),
        ("firstlast", (f, l) => $"{f}{l}"),
        ("first_last", (f, l) => $"{f}_{l}"),
        ("flast", (f, l) => $"{f[0]}{l}"),
        ("f.last", (f, l) => $"{f[0]}.{l}"),
        ("first.l", (f, l) => $"{f}.{l[0]}"),
        ("firstl", (f, l) => $"{f}{l[0]}"),
        ("last.first", (f, l) => $"{l}.{f}"),
        ("last", (f, l) => l),
        ("first", (f, l) => f),
    ];

    /// <summary>The single pattern that explains the published addresses, or null when there is none or the evidence is ambiguous.</summary>
    public static EmailPattern? Observe(IEnumerable<(string FullName, string Email)> published, string domain)
    {
        var hits = new Dictionary<string, (int Count, string Example)>();
        foreach (var (fullName, email) in published)
        {
            var at = email.LastIndexOf('@');
            if (at <= 0 || !string.Equals(email[(at + 1)..], domain, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = NameParts(fullName);
            if (parts is null) continue;
            var local = email[..at].ToLowerInvariant();
            // A pattern only counts when it is the ONLY one that reproduces this person's address (e.g. "first" vs "last" for a one-word local part is not unique).
            var matching = Patterns.Where(p => p.Build(parts.Value.First, parts.Value.Last) == local).Select(p => p.Name).ToList();
            if (matching.Count != 1) continue;
            hits[matching[0]] = hits.TryGetValue(matching[0], out var h) ? (h.Count + 1, h.Example) : (1, email.ToLowerInvariant());
        }
        if (hits.Count == 0) return null;
        var ordered = hits.OrderByDescending(h => h.Value.Count).ToList();
        if (ordered.Count > 1 && ordered[0].Value.Count == ordered[1].Value.Count) return null; // conflicting evidence: infer nothing
        // Single-word patterns are too weak to project onto other people.
        if (ordered[0].Key is "first" or "last") return null;
        return new EmailPattern(ordered[0].Key, ordered[0].Value.Example, ordered[0].Value.Count);
    }

    /// <summary>No pattern was published: the most common one (first.last), explicitly an assumption (Support 0, no example). Only ever shown as "inferred".</summary>
    public static EmailPattern Assume() => new("first.last", "no published example; most common pattern", 0);

    /// <summary>The probable address of <paramref name="fullName"/> under <paramref name="pattern"/>, or null when the name cannot be split safely.</summary>
    public static string? Apply(EmailPattern pattern, string fullName, string domain)
    {
        var parts = NameParts(fullName);
        if (parts is null) return null;
        var build = Patterns.FirstOrDefault(p => p.Name == pattern.Name).Build;
        return build is null ? null : $"{build(parts.Value.First, parts.Value.Last)}@{domain.ToLowerInvariant()}";
    }

    private static (string First, string Last)? NameParts(string fullName)
    {
        var tokens = Regex.Split(ContactFitScorer.Normalize(fullName), "[^a-z]+").Where(t => t.Length > 0).ToArray();
        if (tokens.Length < 2) return null;
        var first = tokens[0];
        var last = tokens[^1];
        return first.Length < 2 || last.Length < 2 ? null : (first, last);
    }
}
