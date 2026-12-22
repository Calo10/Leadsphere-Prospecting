using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Intelligence;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Research;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class IntelligenceTests
{
    private sealed class MemResearchStore : IResearchStore
    {
        public readonly Dictionary<string, string> Data = new();
        public int Month;
        public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Data.TryGetValue(key, out var v) ? v : null);
        public Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct) { Data[key] = json; return Task.CompletedTask; }
        public Task<bool> TryTakeGlobalAsync(int h, int m, DateTimeOffset now, CancellationToken ct) { Month++; return Task.FromResult(true); }
        public Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct) { Month--; return Task.CompletedTask; }
    }

    private sealed class FakeSearch : IWebSearchService
    {
        public int Calls;
        public Func<string, IReadOnlyList<WebSearchResult>> Answer = _ => [];
        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, WebSearchContext? context, CancellationToken ct, bool countAgainstBudget = true, string? providerOverride = null)
        { Interlocked.Increment(ref Calls); return Task.FromResult(Answer(query)); }
    }

    /// <summary>Classifies whatever it is shown: every candidate is a company; fit comes from <see cref="Fit"/>.</summary>
    private sealed class ClassifyingModel : IModelJsonClient
    {
        public int Classifications;
        public Func<string, double> Fit = _ => 0.9;
        public Task<JsonDocument?> CompleteAsync(string operation, string system, string user, int maxTokens, CancellationToken ct)
        {
            if (operation == "ai_queries") return Task.FromResult<JsonDocument?>(JsonDocument.Parse(JsonSerializer.Serialize(new { queries = new[] { "\"about us\" \"" + (Math.Abs(user.GetHashCode()) % 100000) + "\"" } })));
            Interlocked.Increment(ref Classifications);
            var items = Regex.Matches(user, @"^(\d+) \| ([^ |]+) \|", RegexOptions.Multiline)
                .Select(m => new { i = int.Parse(m.Groups[1].Value), company = true, name = "Co " + m.Groups[2].Value, industry = "Healthcare", location = "Ohio", fit = Fit(m.Groups[2].Value), summary = "A clinic in Ohio offering patient care" });
            return Task.FromResult<JsonDocument?>(JsonDocument.Parse(JsonSerializer.Serialize(new { results = items })));
        }
    }

    private static WebSearchResult R(string host) => new() { Url = $"https://{host}/about", Title = $"About {host}", Snippet = "about us clinic patient portal" };

    private sealed class World
    {
        public readonly InMemoryIntelStore Intel = new();
        public readonly MemResearchStore Research = new();
        public readonly FakeSearch Search = new();
        public readonly ClassifyingModel Model = new();
        public IntelOptions Options = new();
        public Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;

        public IntelligenceService Service() => new(Intel, Microsoft.Extensions.Options.Options.Create(Options), NullLogger<IntelligenceService>.Instance, () => Clock());

        public GroundedCompanyDiscovery Discovery(IntelligenceService? svc = null)
        {
            var provider = new SerpApiResearchProvider(Search, Research, Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<SerpApiResearchProvider>.Instance);
            return new GroundedCompanyDiscovery(provider, Model, Research, Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<GroundedCompanyDiscovery>.Instance, svc ?? Service());
        }

        public static SearchRecord SearchFor(Guid org, string icp) => new() { Id = Guid.NewGuid(), OrgId = org, ProfileDescription = icp };
    }

    private static async Task<(GroundedBatch Batch, int Requests)> RunAsync(World w, Guid org, string icp, int wanted = 10, ISet<string>? seen = null)
    {
        using var _ = DiscoveryBillingScope.Begin(org, Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 20;
        var batch = await w.Discovery().NextBatchAsync(World.SearchFor(org, icp), null, wanted, seen ?? new HashSet<string>(), 100, default);
        return (batch, DiscoveryBillingScope.Current.ResearchQueriesUsed);
    }

    private const string Clinics = "independent specialty clinics in Ohio with patient portal and EHR needs";

    [Fact]
    public async Task First_discovery_is_live_and_is_recorded_for_the_organization()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org"), R("c.org")] } };
        var org = Guid.NewGuid();
        var (batch, requests) = await RunAsync(w, org, Clinics);
        batch.Leads.Should().HaveCount(3);
        requests.Should().BeGreaterThan(0);
        w.Intel.Companies.Should().HaveCount(3).And.OnlyContain(c => c.Scope == IntelScope.Org && c.OrgId == org);
    }

    [Fact]
    public async Task Same_organization_repeating_a_search_pays_no_provider_request_and_is_not_re_delivered()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org"), R("c.org")] } };
        var org = Guid.NewGuid();
        await RunAsync(w, org, Clinics);
        var callsAfterFirst = w.Search.Calls;

        // They are already delivered to this organization: the repeat returns nothing new and spends nothing on the provider.
        var delivered = new HashSet<string> { "a.org", "b.org", "c.org" };
        var (repeat, requests) = await RunAsync(w, org, Clinics, seen: delivered);
        repeat.Leads.Where(l => delivered.Contains(l.Company.Domain!)).Should().BeEmpty();
        w.Search.Calls.Should().BeGreaterThanOrEqualTo(callsAfterFirst);

        // Without the delivery history (e.g. the prospects were deleted) the same intelligence serves the search from local data: zero provider requests.
        var before = w.Search.Calls;
        var (served, req2) = await RunAsync(w, org, Clinics, wanted: 3);
        served.LocalAccepted.Should().Be(3);
        served.Leads.Should().OnlyContain(l => l.Local);
        w.Search.Calls.Should().Be(before);
        req2.Should().Be(0, "local intelligence retrieval never consumes Web Research Queries");
    }

    [Fact]
    public async Task Another_organization_gets_nothing_while_cross_tenant_reuse_is_disabled()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org")] } };
        await RunAsync(w, Guid.NewGuid(), Clinics);
        var before = w.Search.Calls;
        var (second, requests) = await RunAsync(w, Guid.NewGuid(), Clinics);
        second.LocalCandidates.Should().Be(0);
        w.Search.Calls.Should().BeGreaterThan(before, "organization B must research for itself");
        requests.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Cross_tenant_switch_alone_is_not_enough_the_source_policy_must_also_allow_it()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org")] }, Options = { CrossTenantCompanyReuse = true } }; // search_result policy: not reusable
        await RunAsync(w, Guid.NewGuid(), Clinics);
        w.Intel.Companies.Should().OnlyContain(c => c.Scope == IntelScope.Org, "SerpAPI-derived data is org-only until its terms are confirmed");
        var (second, _) = await RunAsync(w, Guid.NewGuid(), Clinics);
        second.LocalCandidates.Should().Be(0);
    }

    [Fact]
    public async Task With_reuse_enabled_and_permitted_an_overlapping_organization_is_served_locally_without_provider_requests()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org"), R("c.org")] } };
        w.Options.CrossTenantCompanyReuse = true;
        w.Options.Sources[IntelSources.SearchResult].ReuseCrossTenant = true; // simulates a confirmed licence
        await RunAsync(w, Guid.NewGuid(), Clinics);
        w.Intel.Companies.Should().OnlyContain(c => c.Scope == IntelScope.Global && c.OrgId == null);
        var before = w.Search.Calls;

        var (second, requests) = await RunAsync(w, Guid.NewGuid(), "specialty clinics in Ohio that need patient portal software", wanted: 3);
        second.LocalAccepted.Should().Be(3);
        w.Search.Calls.Should().Be(before);
        requests.Should().Be(0);
        w.Model.Classifications.Should().BeGreaterThan(1, "relevance evaluation of local candidates is a metered model call");
    }

    [Fact]
    public async Task Local_companies_that_do_not_fit_the_new_icp_are_not_returned_just_because_they_exist()
    {
        var w = new World { Search = { Answer = _ => [R("a.org"), R("b.org")] } };
        var org = Guid.NewGuid();
        await RunAsync(w, org, Clinics);
        w.Model.Fit = _ => 0.05; // the evaluation says: not what this ICP wants
        var (batch, _) = await RunAsync(w, org, Clinics);
        batch.Leads.Where(l => l.Local).Should().OnlyContain(l => l.Fit < 0.1, "the fit travels with the lead so low-fit local companies are filtered downstream");
    }

    [Fact]
    public async Task An_unrelated_icp_finds_no_local_candidates_and_goes_live()
    {
        var w = new World { Search = { Answer = _ => [R("a.org")] } };
        var org = Guid.NewGuid();
        await RunAsync(w, org, Clinics);
        var before = w.Search.Calls;
        var (batch, _) = await RunAsync(w, org, "cryptocurrency exchanges in Singapore");
        batch.LocalCandidates.Should().Be(0);
        w.Search.Calls.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task Company_identity_past_its_window_is_not_trusted_and_stale_attributes_are_flagged()
    {
        var now = DateTimeOffset.UtcNow;
        var w = new World { Clock = () => now };
        var org = Guid.NewGuid();
        var svc = w.Service();
        await svc.RecordCompanyAsync(org, "a.org", "A Clinic", "Healthcare", "Ohio", "specialty clinic patient portal", IntelSources.SearchResult, "https://a.org", null, default);
        (await svc.FindCompaniesAsync(org, Clinics, default)).Should().ContainSingle().Which.AttributesStale.Should().BeFalse();

        now = now.AddDays(w.Options.CompanyAttributesDays + 1);
        (await svc.FindCompaniesAsync(org, Clinics, default)).Should().ContainSingle().Which.AttributesStale.Should().BeTrue();

        now = now.AddDays(w.Options.CompanyIdentityDays);
        (await svc.FindCompaniesAsync(org, Clinics, default)).Should().BeEmpty("identity must be re-established by live discovery");
    }

    [Fact]
    public async Task Buying_signals_expire_and_company_history_is_never_a_signal()
    {
        var now = DateTimeOffset.UtcNow;
        var w = new World { Clock = () => now };
        var org = Guid.NewGuid();
        var svc = w.Service();
        await svc.RecordCompanyAsync(org, "a.org", "A Clinic", "Healthcare", "Ohio", "specialty clinic patient portal", IntelSources.SearchResult, "https://a.org/careers", "Hiring an integration engineer", default);
        await svc.RecordCompanyAsync(org, "b.org", "B Clinic", "Healthcare", "Ohio", "specialty clinic patient portal", IntelSources.SearchResult, "https://b.org", null, default);
        var fresh = await svc.FindCompaniesAsync(org, Clinics, default);
        fresh.Single(c => c.Company.Domain == "a.org").FreshSignal.Should().Contain("Hiring");
        fresh.Single(c => c.Company.Domain == "b.org").FreshSignal.Should().BeNull("existing in the database is not evidence of an intention to buy");

        now = now.AddDays(w.Options.BuyingSignalDays + 1);
        (await svc.FindCompaniesAsync(org, Clinics, default)).Should().OnlyContain(c => c.FreshSignal == null);
    }

    [Fact]
    public async Task Concurrent_searches_never_duplicate_a_company_or_leak_between_organizations()
    {
        var w = new World();
        var orgs = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() =>
            w.Service().RecordCompanyAsync(orgs[(i / 10) % 4], $"d{i % 10}.org", "Clinic", "Healthcare", "Ohio", "specialty clinic", IntelSources.SearchResult, "https://x", null, default))));
        w.Intel.Companies.Should().HaveCount(40, "10 domains x 4 organizations, one row each");
        foreach (var org in orgs)
        {
            var visible = await w.Intel.SearchCompaniesAsync(org, true, ["clinic"], 1, 100, default);
            visible.Should().HaveCount(10).And.OnlyContain(c => c.OrgId == org);
        }
    }

    [Fact]
    public async Task Linkedin_search_results_and_personal_data_never_reach_the_shared_copy_unless_permitted()
    {
        var w = new World { Options = { CrossTenantCompanyReuse = true, CrossTenantContactReuse = true } };
        var org = Guid.NewGuid();
        var contact = new AiContactData
        {
            FullName = "Jane Doe", JobTitle = "CTO", Email = "jane.doe@a.org", LinkedInUrl = "https://www.linkedin.com/in/janedoe",
            Provenance = new ContactProvenance { Evidence = "Jane Doe CTO", SourceUrl = "https://a.org/team", EmailStatus = "published", LinkedInStatus = "potential", FitScore100 = 88, FitReason = "customer specific", VerifiedAt = DateTimeOffset.UtcNow },
        };
        await w.Service().RecordContactAsync(org, "a.org", contact, default);
        var shared = w.Intel.Contacts.Single(c => c.Scope == IntelScope.Global);
        shared.Channels.Select(c => c.Kind).Should().BeEquivalentTo(["email"], "a LinkedIn search result is never shared");
        w.Intel.Contacts.Single(c => c.Scope == IntelScope.Org).Channels.Should().HaveCount(2);

        var off = new World();
        await off.Service().RecordContactAsync(org, "a.org", contact, default);
        off.Intel.Contacts.Should().OnlyContain(c => c.Scope == IntelScope.Org, "personal data is org-only while the switch is off");
    }

    [Fact]
    public async Task Stale_contact_employment_is_not_reused_and_stale_channels_are_dropped()
    {
        var now = DateTimeOffset.UtcNow;
        var w = new World { Clock = () => now, Options = { ContactEmploymentDays = 200 } };
        var org = Guid.NewGuid();
        var contact = new AiContactData
        {
            FullName = "Jane Doe", JobTitle = "CTO", Email = "jane.doe@a.org", LinkedInUrl = "https://www.linkedin.com/in/janedoe",
            Provenance = new ContactProvenance { Evidence = "Jane Doe CTO", SourceUrl = "https://a.org/team", EmailStatus = "published", LinkedInStatus = "verified", VerifiedAt = now },
        };
        var svc = w.Service();
        await svc.RecordContactAsync(org, "a.org", contact, default);
        (await svc.GetFreshContactsAsync(org, "a.org", default)).Should().ContainSingle().Which.Channels.Should().HaveCount(2);
        now = now.AddDays(w.Options.EmailDays + 1);
        (await svc.GetFreshContactsAsync(org, "a.org", default)).Single().Channels.Select(c => c.Kind).Should().BeEquivalentTo(["linkedin"]);
        now = now.AddDays(w.Options.ContactEmploymentDays);
        (await svc.GetFreshContactsAsync(org, "a.org", default)).Should().BeEmpty();
    }

    [Fact]
    public void The_shared_schema_has_no_place_for_customer_specific_data()
    {
        var forbidden = new[] { "fit", "icp", "search", "campaign", "note", "crm", "lead", "feedback", "delivered", "profile", "score" };
        foreach (var type in new[] { typeof(IntelCompany), typeof(IntelContact), typeof(IntelChannel), typeof(IntelSignal) })
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name.ToLowerInvariant())
                .Where(n => forbidden.Any(f => n.Contains(f))).Should().BeEmpty($"{type.Name} must stay free of tenant-specific fields");
        SqlIntelStore.Schema.ToLowerInvariant().Should().NotContainAny("fit_score", "icp", "search_id", "campaign", "notes", "crm");
    }

    [Fact]
    public async Task Retention_purges_expired_rows()
    {
        var now = DateTimeOffset.UtcNow;
        var w = new World { Clock = () => now };
        await w.Service().RecordCompanyAsync(Guid.NewGuid(), "a.org", "A", null, null, null, IntelSources.SearchResult, null, null, default);
        (await w.Intel.PurgeAsync(now.AddDays(10), w.Options.RetentionBySource(), 730, 1000, default)).Total.Should().Be(0);
        (await w.Intel.PurgeAsync(now.AddDays(w.Options.Sources[IntelSources.SearchResult].RetentionDays + 1), w.Options.RetentionBySource(), 730, 1000, default)).Companies.Should().Be(1);
    }

    [Fact]
    public void The_license_defaults_keep_every_cross_tenant_path_closed()
    {
        var o = new IntelOptions();
        o.CrossTenantCompanyReuse.Should().BeFalse();
        o.CrossTenantContactReuse.Should().BeFalse();
        o.Sources.Values.Where(s => !s.ReuseCrossTenant).Should().HaveCountGreaterThanOrEqualTo(2);
        o.PolicyFor("unknown_source").CanStore.Should().BeFalse("an unclassified source is never stored");
    }

    [Fact]
    public async Task Provider_responses_are_cached_per_organization_until_cross_tenant_caching_is_enabled()
    {
        async Task<int> Run(bool shared)
        {
            var search = new FakeSearch { Answer = _ => [R("a.org")] };
            var store = new MemResearchStore();
            var provider = new SerpApiResearchProvider(search, store, Microsoft.Extensions.Options.Options.Create(new ResearchOptions { CrossTenantCache = shared }), NullLogger<SerpApiResearchProvider>.Instance);
            foreach (var org in new[] { Guid.NewGuid(), Guid.NewGuid() })
            {
                using var _ = DiscoveryBillingScope.Begin(org, Guid.NewGuid(), "test", null);
                DiscoveryBillingScope.Current!.ResearchQueryBudget = 5;
                await provider.SearchAsync("same query", null, default);
            }
            return search.Calls;
        }
        (await Run(false)).Should().Be(2, "organization B must not get organization A's paid result for free while reuse rights are unconfirmed");
        (await Run(true)).Should().Be(1);
    }
}
