using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeadSphere.Discovery.Function.Services;

public sealed record EvidencePage(string Url, string Text);

public sealed record PersonLink(string Url, string? AnchorName);

/// <summary>Everything actually fetched from a company's own public pages. It is the only source a contact may be built from.</summary>
public sealed class CompanyEvidence
{
    public string Domain { get; init; } = string.Empty;
    public List<EvidencePage> Pages { get; } = [];
    public HashSet<string> Emails { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Phone numbers found on the pages (tel links and visible text): digits-only key, as-written display value.</summary>
    public Dictionary<string, string> Phones { get; } = new(StringComparer.Ordinal);
    public IEnumerable<string> PhoneDigits => Phones.Keys;
    public List<PersonLink> LinkedIn { get; } = [];

    /// <summary>True when the host was refused before any request (not a plain public DNS name).</summary>
    public bool Blocked { get; set; }

    /// <summary>True when the site's robots.txt asks automated agents not to read it: nothing was fetched.</summary>
    public bool RobotsDisallowed { get; set; }

    public bool IsEmpty => Pages.Count == 0;
    public string CombinedText => string.Join("\n\n", Pages.Select(p => $"[{p.Url}]\n{p.Text}"));
}

public interface IContactEvidenceCollector
{
    Task<CompanyEvidence> CollectAsync(string domain, CancellationToken cancellationToken);
}

/// <summary>
/// Fetches the pages of a company site that usually name people (team, leadership, about, contact) with plain HTTP. No search provider, no
/// paid API. Hosts are untrusted (they come from a language model): see <see cref="PublicHostGuard"/>.
/// </summary>
public sealed class ContactEvidenceCollector : IContactEvidenceCollector
{
    public const string HttpClientName = "ContactEvidence";

    private static readonly string[] StaticPaths =
    [
        "/team", "/our-team", "/leadership", "/management", "/executive-team", "/people", "/about", "/about-us", "/company", "/contact", "/contact-us",
        "/equipo", "/nuestro-equipo", "/quienes-somos", "/nosotros", "/liderazgo", "/contacto",
    ];

    private static readonly Regex NavKeyword = new(@"team|leadership|management|people|about|company|staff|equipo|nosotros|quienes|liderazgo|directiv|contact",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EmailRegex = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex PhoneRegex = new(@"(?<![\d])\+?\d[\d\s().\-]{6,18}\d(?![\d])", RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AIPoweredSearchOptions _options;
    private readonly ILogger<ContactEvidenceCollector> _logger;

    public ContactEvidenceCollector(IHttpClientFactory httpClientFactory, IOptions<AIPoweredSearchOptions> options, ILogger<ContactEvidenceCollector> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<CompanyEvidence> CollectAsync(string domain, CancellationToken cancellationToken)
    {
        var evidence = new CompanyEvidence { Domain = domain };
        if (!PublicHostGuard.LooksLikePublicHostName(domain))
        {
            evidence.Blocked = true;
            return evidence;
        }

        var host = domain.Trim().ToLowerInvariant();
        var baseUri = new Uri($"https://{host}/");
        var maxPages = Math.Max(1, _options.ContactMaxPagesPerCompany);
        var maxChars = Math.Max(2000, _options.ContactMaxEvidenceChars);
        var fetched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new List<Uri>();

        // Respect robots.txt (our crawler identifies itself as LeadSphereDiscoveryBot). Some sites only answer on www.
        var robots = await FetchRobotsAsync(baseUri, cancellationToken);
        if (!robots.IsAllowed("/"))
        {
            evidence.RobotsDisallowed = true;
            return evidence;
        }

        // Homepage first: it tells us which team/about pages this particular site really has.
        var home = await FetchAsync(baseUri, cancellationToken);
        if (home is null && !host.StartsWith("www.", StringComparison.Ordinal))
        {
            var www = new Uri($"https://www.{host}/");
            home = await FetchAsync(www, cancellationToken);
            if (home is not null) baseUri = www;
        }
        if (home is not null)
        {
            baseUri = new Uri(home.Value.Uri.GetLeftPart(UriPartial.Authority) + "/");
            Absorb(evidence, home.Value.Uri, home.Value.Html);
            fetched.Add(Key(home.Value.Uri));
            queue.AddRange(DiscoverNavLinks(home.Value.Html, home.Value.Uri).Where(u => robots.IsAllowed(u.AbsolutePath)).Take(4));
        }
        foreach (var path in StaticPaths)
            if (robots.IsAllowed(path)) queue.Add(new Uri(baseUri, path));

        var targets = queue.Where(u => fetched.Add(Key(u))).Take(maxPages * 3).ToList();
        using var gate = new SemaphoreSlim(3);
        var tasks = targets.Select(async uri =>
        {
            await gate.WaitAsync(cancellationToken);
            try { return await FetchAsync(uri, cancellationToken); }
            finally { gate.Release(); }
        }).ToList();
        var results = await Task.WhenAll(tasks);

        var useful = results.Where(r => r is not null).Select(r => r!.Value)
            .OrderByDescending(r => PagePriority(r.Uri))
            .Take(maxPages - (home is null ? 0 : 1))
            .ToList();
        foreach (var page in useful)
            Absorb(evidence, page.Uri, page.Html);

        // Keep the most informative pages within the evidence budget.
        var budget = maxChars;
        var kept = new List<EvidencePage>();
        foreach (var page in evidence.Pages.OrderByDescending(p => PagePriority(new Uri(p.Url))))
        {
            if (budget <= 0) break;
            var text = page.Text.Length > budget ? page.Text[..budget] : page.Text;
            kept.Add(page with { Text = text });
            budget -= text.Length;
        }
        evidence.Pages.Clear();
        evidence.Pages.AddRange(kept);
        _logger.LogDebug("Contact evidence for {Domain}: {Pages} pages, {Emails} emails, {Phones} phones, {LinkedIn} LinkedIn links",
            domain, evidence.Pages.Count, evidence.Emails.Count, evidence.Phones.Count, evidence.LinkedIn.Count);
        return evidence;
    }

    private async Task<RobotsRules> FetchRobotsAsync(Uri baseUri, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "/robots.txt"));
            request.Headers.TryAddWithoutValidation("User-Agent", "LeadSphereDiscoveryBot/1.0");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 500_000) return RobotsRules.AllowAll;
            var type = response.Content.Headers.ContentType?.MediaType ?? "text/plain";
            if (type.Contains("html", StringComparison.OrdinalIgnoreCase)) return RobotsRules.AllowAll;
            return RobotsRules.Parse(await response.Content.ReadAsStringAsync(cancellationToken), "leadspherediscoverybot");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return RobotsRules.AllowAll;
        }
    }

    private static string BareHost(string host) => host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    private static string Key(Uri uri) => uri.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant();

    private static int PagePriority(Uri uri)
    {
        var p = uri.AbsolutePath.ToLowerInvariant();
        if (Regex.IsMatch(p, "team|leadership|management|people|staff|equipo|liderazgo|directiv")) return 3;
        if (Regex.IsMatch(p, "about|company|nosotros|quienes")) return 2;
        if (Regex.IsMatch(p, "contact")) return 1;
        return 0;
    }

    private IEnumerable<Uri> DiscoverNavLinks(string html, Uri baseUri)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.DocumentNode.SelectNodes("//a[@href]") ?? Enumerable.Empty<HtmlNode>())
        {
            var href = WebUtility.HtmlDecode(a.GetAttributeValue("href", string.Empty)).Trim();
            if (href.Length == 0 || href.StartsWith('#') || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Uri.TryCreate(baseUri, href, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                continue;
            if (!string.Equals(BareHost(uri.Host), BareHost(baseUri.Host), StringComparison.OrdinalIgnoreCase)) continue;
            if (!NavKeyword.IsMatch(uri.AbsolutePath) || uri.AbsolutePath.Count(c => c == '/') > 3) continue;
            if (seen.Add(Key(uri))) yield return uri;
        }
    }

    private async Task<(Uri Uri, string Html)?> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", "LeadSphereDiscoveryBot/1.0");
            request.Headers.TryAddWithoutValidation("Accept-Language", "en,es;q=0.8");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            if (!(response.Content.Headers.ContentType?.MediaType ?? string.Empty).Contains("html", StringComparison.OrdinalIgnoreCase)) return null;
            if (response.Content.Headers.ContentLength is > 3_000_000) return null;
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            return html.Length > 3_000_000 ? null : (response.RequestMessage?.RequestUri ?? uri, html);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            _logger.LogDebug(ex, "Failed to fetch {Url}", uri);
            return null;
        }
    }

    private static void Absorb(CompanyEvidence evidence, Uri uri, string html)
    {
        var text = ToText(html, out var mailtos, out var tels);
        if (string.IsNullOrWhiteSpace(text)) return;
        evidence.Pages.Add(new EvidencePage(uri.GetLeftPart(UriPartial.Path), text));
        foreach (var m in mailtos) evidence.Emails.Add(m);
        foreach (Match m in EmailRegex.Matches(text)) evidence.Emails.Add(m.Value.ToLowerInvariant().TrimEnd('.'));
        foreach (var t in tels) AddPhone(evidence, t);
        foreach (Match m in PhoneRegex.Matches(text)) AddPhone(evidence, m.Value);
        foreach (var link in SocialLinkExtractor.ExtractPersonalLinkedInContacts(html))
            if (link.LinkedInUrl is { } url && !evidence.LinkedIn.Any(l => string.Equals(l.Url, url, StringComparison.OrdinalIgnoreCase)))
                evidence.LinkedIn.Add(new PersonLink(url, link.FullName));
    }

    private static void AddPhone(CompanyEvidence evidence, string raw)
    {
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length is >= 8 and <= 15) evidence.Phones.TryAdd(digits, raw.Trim());
    }

    /// <summary>Visible text with line breaks at block boundaries (so person cards stay separate), plus mailto/tel targets.</summary>
    public static string ToText(string html, out List<string> mailtos, out List<string> tels)
    {
        mailtos = [];
        tels = [];
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        foreach (var node in doc.DocumentNode.SelectNodes("//script|//style|//noscript|//svg|//iframe|//template") ?? Enumerable.Empty<HtmlNode>())
            node.Remove();
        foreach (var a in doc.DocumentNode.SelectNodes("//a[@href]") ?? Enumerable.Empty<HtmlNode>())
        {
            var href = WebUtility.HtmlDecode(a.GetAttributeValue("href", string.Empty)).Trim();
            if (href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                var email = href["mailto:".Length..].Split('?', 2)[0].Trim().ToLowerInvariant();
                if (email.Contains('@')) mailtos.Add(email);
            }
            else if (href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                tels.Add(href["tel:".Length..].Trim());
        }
        foreach (var node in (doc.DocumentNode.SelectNodes("//br|//p|//div|//li|//h1|//h2|//h3|//h4|//h5|//h6|//tr|//td|//section|//article|//figcaption|//header|//footer") ?? Enumerable.Empty<HtmlNode>()).ToList())
            node.ParentNode?.InsertAfter(doc.CreateTextNode("\n"), node);
        var text = WebUtility.HtmlDecode(doc.DocumentNode.InnerText);
        var lines = text.Split('\n').Select(l => Regex.Replace(l, @"[ \t ]+", " ").Trim()).Where(l => l.Length > 0);
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (sb.Length > 12000) break;
            sb.AppendLine(line);
        }
        return sb.ToString().Trim();
    }
}

/// <summary>Minimal robots.txt reader: the group for our agent (else "*"), longest matching Allow/Disallow wins.</summary>
public sealed class RobotsRules
{
    private readonly List<(string Path, bool Allow)> _rules;
    private RobotsRules(List<(string, bool)> rules) => _rules = rules;
    public static RobotsRules AllowAll { get; } = new([]);

    public static RobotsRules Parse(string text, string agent)
    {
        var groups = new List<(List<string> Agents, List<(string, bool)> Rules)>();
        List<string>? currentAgents = null;
        var lastWasAgent = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var key = line[..idx].Trim().ToLowerInvariant();
            var value = line[(idx + 1)..].Trim();
            if (key == "user-agent")
            {
                if (!lastWasAgent || currentAgents is null) { currentAgents = []; groups.Add((currentAgents, [])); }
                currentAgents.Add(value.ToLowerInvariant());
                lastWasAgent = true;
            }
            else if ((key == "disallow" || key == "allow") && currentAgents is not null)
            {
                lastWasAgent = false;
                if (value.Length > 0) groups[^1].Rules.Add((value, key == "allow"));
            }
            else lastWasAgent = false;
        }
        var own = groups.Where(g => g.Agents.Any(a => a != "*" && agent.Contains(a))).SelectMany(g => g.Rules).ToList();
        var chosen = own.Count > 0 ? own : groups.Where(g => g.Agents.Contains("*")).SelectMany(g => g.Rules).ToList();
        return new RobotsRules(chosen);
    }

    public bool IsAllowed(string path)
    {
        if (string.IsNullOrEmpty(path)) path = "/";
        (string Path, bool Allow)? best = null;
        foreach (var rule in _rules)
        {
            var p = rule.Path.TrimEnd('*');
            var matches = p.EndsWith('$') ? path == p.TrimEnd('$') : path.StartsWith(p, StringComparison.Ordinal);
            if (matches && (best is null || p.Length > best.Value.Path.TrimEnd('*').Length || (p.Length == best.Value.Path.TrimEnd('*').Length && rule.Allow))) best = rule;
        }
        return best is null || best.Value.Allow;
    }
}
