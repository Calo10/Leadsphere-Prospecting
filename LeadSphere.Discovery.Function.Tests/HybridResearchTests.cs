using System.Text.Json;
using FluentAssertions;
using LeadSphere.Discovery.Function.Billing;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Research;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

public class HybridResearchTests
{
    private sealed class MemStore : IResearchStore
    {
        public Dictionary<string, string> Data = new();
        public int Hour, Month; public int HourlyLimit = 1000;
        public Task<string?> GetAsync(string key, CancellationToken ct) => Task.FromResult(Data.TryGetValue(key, out var v) ? v : null);
        public Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct) { Data[key] = json; return Task.CompletedTask; }
        public Task<bool> TryTakeGlobalAsync(int h, int m, DateTimeOffset now, CancellationToken ct) { if (Hour >= Math.Min(h, HourlyLimit) || Month >= m) return Task.FromResult(false); Hour++; Month++; return Task.FromResult(true); }
        public Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct) { Hour--; Month--; return Task.CompletedTask; }
    }

    private sealed class FakeSearch : IWebSearchService
    {
        public int Calls; public Func<string, IReadOnlyList<WebSearchResult>> Answer = _ => [];
        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, WebSearchContext? context, CancellationToken ct, bool countAgainstBudget = true, string? providerOverride = null)
        { Calls++; return Task.FromResult(Answer(query)); }
    }

    private static SerpApiResearchProvider Provider(FakeSearch s, MemStore st, ResearchOptions? o = null) =>
        new(s, st, Microsoft.Extensions.Options.Options.Create(o ?? new ResearchOptions()), NullLogger<SerpApiResearchProvider>.Instance);

    private static WebSearchResult R(string url, string title = "t", string? snip = null) => new() { Url = url, Title = title, Snippet = snip };

    [Fact]
    public async Task A_cached_query_is_free_and_never_counts_as_a_provider_request()
    {
        var search = new FakeSearch { Answer = _ => [R("https://acme.com")] };
        var store = new MemStore();
        var provider = Provider(search, store);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        var scope = DiscoveryBillingScope.Current!;
        scope.ResearchQueryBudget = 5;

        var first = await provider.SearchAsync("nearshore software", null, default);
        var second = await provider.SearchAsync("Nearshore Software ", null, default); // normalised: same key

        first.Billable.Should().BeTrue();
        second.FromCache.Should().BeTrue();
        second.Billable.Should().BeFalse();
        search.Calls.Should().Be(1);
        scope.ResearchQueriesUsed.Should().Be(1);
        scope.ResearchCacheHits.Should().Be(1);
        store.Month.Should().Be(1);
    }

    [Fact]
    public async Task The_per_search_budget_stops_provider_calls_without_touching_the_global_counter()
    {
        var search = new FakeSearch { Answer = q => [R("https://" + q.Replace(" ", "") + ".com")] };
        var store = new MemStore();
        var provider = Provider(search, store);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 2;

        (await provider.SearchAsync("q one", null, default)).Billable.Should().BeTrue();
        (await provider.SearchAsync("q two", null, default)).Billable.Should().BeTrue();
        var third = await provider.SearchAsync("q three", null, default);

        third.Limitation.Should().Be("search_budget_exhausted");
        third.Results.Should().BeEmpty();
        search.Calls.Should().Be(2);
        store.Month.Should().Be(2);
        DiscoveryBillingScope.Current.ResearchBudgetExhausted.Should().BeTrue();
    }

    [Fact]
    public async Task The_global_provider_capacity_is_shared_and_refuses_before_calling_the_provider()
    {
        var search = new FakeSearch { Answer = _ => [R("https://x.com")] };
        var store = new MemStore { HourlyLimit = 1 };
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 10;
        var a = Provider(search, store);
        var b = Provider(search, store); // another job/instance, same store

        (await a.SearchAsync("one query", null, default)).Billable.Should().BeTrue();
        var refused = await b.SearchAsync("another query", null, default);

        refused.Limitation.Should().Be("global_capacity_exhausted");
        search.Calls.Should().Be(1);
        DiscoveryBillingScope.Current.ResearchQueriesUsed.Should().Be(1); // the refused request was given back
    }

    [Fact]
    public async Task A_failed_provider_call_gives_the_unit_back_for_the_retry()
    {
        var search = new FakeSearch { Answer = _ => throw new HttpRequestException("boom") };
        var store = new MemStore();
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 3;
        var provider = Provider(search, store);

        var result = await provider.SearchAsync("will fail", null, default);

        result.Limitation.Should().Be("provider_unavailable");
        DiscoveryBillingScope.Current.ResearchQueriesUsed.Should().Be(0);
        store.Month.Should().Be(0);
    }

    private sealed class ScriptedModel : IModelJsonClient
    {
        public List<string> Ops = [];
        public Task<JsonDocument?> CompleteAsync(string operation, string system, string user, int maxTokens, CancellationToken ct)
        {
            Ops.Add(operation);
            return Task.FromResult<JsonDocument?>(operation switch
            {
                "ai_queries" => JsonDocument.Parse("""{"queries":["nearshore software development company","custom software outsourcing firm"]}"""),
                _ => JsonDocument.Parse("""{"results":[{"i":0,"company":true,"name":"Acme Soft","fit":0.9,"summary":"Nearshore studio"},{"i":1,"company":false},{"i":2,"company":true,"name":"Beta Labs","fit":0.7}]}"""),
            });
        }
    }

    [Fact]
    public async Task Companies_come_from_real_results_with_the_providers_own_domain_and_directories_are_dropped()
    {
        var search = new FakeSearch
        {
            Answer = _ => [R("https://www.acmesoft.com/services", "Acme Soft", "nearshore"), R("https://clutch.co/developers", "Top developers"), R("https://betalabs.io/", "Beta Labs")],
        };
        var model = new ScriptedModel();
        var grounded = new GroundedCompanyDiscovery(Provider(search, new MemStore()), model, new MemStore(), Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<GroundedCompanyDiscovery>.Instance);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 10;

        var batch = await grounded.NextBatchAsync(new SearchRecord { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), ProfileDescription = "nearshore software" }, null, 5, new HashSet<string>(), 100, default);

        batch.Leads.Select(l => l.Company.Domain).Should().BeEquivalentTo("acmesoft.com", "betalabs.io");
        batch.Leads.Should().OnlyContain(l => l.SourceUrl.StartsWith("https://"));
        model.Ops.Should().Contain("ai_queries").And.Contain("ai_classify");
    }

    [Fact]
    public async Task The_query_plan_is_checkpointed_so_a_redelivered_job_does_not_replan()
    {
        var store = new MemStore();
        var search = new FakeSearch { Answer = _ => [R("https://acmesoft.com")] };
        var rec = new SearchRecord { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), ProfileDescription = "x" };
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 10;
        var m1 = new ScriptedModel();
        await new GroundedCompanyDiscovery(Provider(search, store), m1, store, Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<GroundedCompanyDiscovery>.Instance)
            .NextBatchAsync(rec, null, 3, new HashSet<string>(), 100, default);
        var m2 = new ScriptedModel();
        await new GroundedCompanyDiscovery(Provider(search, store), m2, store, Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<GroundedCompanyDiscovery>.Instance)
            .NextBatchAsync(rec, null, 3, new HashSet<string>(), 100, default);

        m1.Ops.Should().Contain("ai_queries");
        m2.Ops.Should().NotContain("ai_queries");
    }

    [Fact]
    public void A_linkedin_profile_from_search_results_needs_the_full_name_and_the_company()
    {
        var results = new List<WebSearchResult>
        {
            R("https://www.linkedin.com/in/jane-doe-123", "Jane Doe - CTO - Acme Soft | LinkedIn"),
            R("https://www.linkedin.com/in/jane-smith", "Jane Smith - CTO - Acme Soft | LinkedIn"),
            R("https://www.linkedin.com/in/john-doe", "John Doe - Engineer - Other Corp | LinkedIn"),
        };
        LinkedInLookup.Match(results, "Jane Doe", "Acme Soft", "acmesoft.com").Should().Contain("jane-doe-123");
        LinkedInLookup.Match(results.Skip(1), "Jane Doe", "Acme Soft", "acmesoft.com").Should().BeNull();
        LinkedInLookup.Match(results.Take(1), "Jane Doe", "Different Inc", "different.com").Should().BeNull();
        LinkedInLookup.Match([R("https://acme.com/team", "Jane Doe Acme Soft")], "Jane Doe", "Acme Soft", "acmesoft.com").Should().BeNull();
    }

    [Fact]
    public void Scraped_text_with_lone_surrogates_does_not_crash_the_verifier()
    {
        var broken = "Jane Doe \uD83D Chief Executive Officer \uDE00 acme \U0001F600";
        var act = () => ContactEvidenceVerifier.NormalizeWithMap(broken);
        act.Should().NotThrow();
        var n = ContactEvidenceVerifier.NormalizeWithMap(broken).Normalized;
        n.Should().Contain("jane doe").And.Contain("chief executive officer");
        ContactFitScorer.Normalize("CEO \uD83D Founder").Should().Contain("ceo");
    }

    [Fact]
    public async Task A_page_of_nine_results_with_new_companies_still_paginates()
    {
        var calls = new List<int?>();
        var search = new FakeSearch();
        search.Answer = q => Enumerable.Range(0, 9).Select(i => R($"https://org{calls.Count}-{i}.com/about", $"Org {calls.Count} {i}", "about us")).ToList();
        var store = new MemStore();
        store.Data["plan:" + Guid.Empty.ToString("N")] = "[]";
        var model = new ScriptedModel();
        var searchRecord = new SearchRecord { Id = Guid.NewGuid(), OrgId = Guid.NewGuid(), ProfileDescription = "clinics" };
        store.Data["plan:" + searchRecord.Id.ToString("N")] = System.Text.Json.JsonSerializer.Serialize(new[] { new { Q = "\"about us\" \"clinic\"", Page = 0, Done = false } });
        var grounded = new GroundedCompanyDiscovery(Provider(search, store), model, store, Microsoft.Extensions.Options.Options.Create(new ResearchOptions()), NullLogger<GroundedCompanyDiscovery>.Instance);
        using var _ = DiscoveryBillingScope.Begin(Guid.NewGuid(), Guid.NewGuid(), "test", null);
        DiscoveryBillingScope.Current!.ResearchQueryBudget = 10;
        await grounded.NextBatchAsync(searchRecord, null, 30, new HashSet<string>(), 100, default);
        search.Calls.Should().BeGreaterThan(1, "a 9-result page that produced new companies is a full page");
    }
}
