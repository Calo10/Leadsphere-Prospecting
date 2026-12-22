using System.Reflection;
using Dapper;
using FluentAssertions;
using LeadSphere.Discovery.Function.Intelligence;
using LeadSphere.Discovery.Function.Models;
using LeadSphere.Discovery.Function.Research;
using LeadSphere.Discovery.Function.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>Cross-organization isolation of the intelligence layer on the real DEV database: direct queries, search results, contact enrichment, cached research, background jobs.</summary>
[Collection("devsql")]
public class TenantIsolationTests : IAsyncLifetime
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private readonly SqlIntelStore _store = new(DevDb.Factory);
    private static string D(string n) => n + DevDb.Suffix;

    public async Task InitializeAsync() { if (DevDb.Available) { await _store.EnsureSchemaAsync(default); await DevDb.CleanAsync(); } }
    public async Task DisposeAsync() { if (DevDb.Available) { await DevDb.CleanAsync(); await new SqlResearchStore(DevDb.Factory).InvalidateOrgAsync(A, default); await new SqlResearchStore(DevDb.Factory).InvalidateOrgAsync(B, default); } }

    private static IntelCompany Co(string domain, Guid? org) => new()
    {
        Scope = org is null ? IntelScope.Global : IntelScope.Org, OrgId = org, Domain = domain, Name = "Secret " + (org?.ToString("N")[..6] ?? "global"), Description = "clinic patient portal", SourceType = IntelSources.SearchResult,
        FirstSeenAt = DateTimeOffset.UtcNow, IdentityVerifiedAt = DateTimeOffset.UtcNow, AttributesVerifiedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(90),
    };

    [DevSqlFact]
    public async Task Direct_store_queries_never_return_another_organizations_rows_with_or_without_global_reads()
    {
        await _store.UpsertCompanyAsync(Co(D("shared"), A), default);
        await _store.UpsertCompanyAsync(Co(D("onlya"), A), default);
        await _store.UpsertCompanyAsync(Co(D("onlyb"), B), default);
        await _store.UpsertCompanyAsync(Co(D("shared"), null), default);   // a global row exists (as it would once licensing is confirmed)
        await _store.UpsertContactAsync(new IntelContact { Scope = IntelScope.Org, OrgId = A, Domain = D("shared"), FullName = "A Person", EvidenceQuote = "q", EvidenceUrl = "https://x", FirstSeenAt = DateTimeOffset.UtcNow, VerifiedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(90) }, default);
        await _store.UpsertSignalAsync(new IntelSignal { Scope = IntelScope.Org, OrgId = A, Domain = D("shared"), Summary = "A's private signal", EvidenceUrl = "https://x", ObservedAt = DateTimeOffset.UtcNow, ValidUntil = DateTimeOffset.UtcNow.AddDays(10) }, default);

        foreach (var includeGlobal in new[] { false, true })
        {
            var seen = await _store.SearchCompaniesAsync(B, includeGlobal, ["clinic"], 1, 100, default);
            seen.Where(c => c.Domain.EndsWith(DevDb.Suffix)).Should().OnlyContain(c => c.OrgId == B || (includeGlobal && c.Scope == IntelScope.Global), $"includeGlobal={includeGlobal}");
            seen.Should().NotContain(c => c.OrgId == A);
            (await _store.GetContactsAsync(B, includeGlobal, D("shared"), default)).Should().BeEmpty();
            (await _store.GetSignalsAsync(B, includeGlobal, D("shared"), DateTimeOffset.UtcNow, default)).Should().BeEmpty();
        }
        (await _store.SearchCompaniesAsync(B, false, ["clinic"], 1, 100, default)).Should().NotContain(c => c.Scope == IntelScope.Global, "global rows are unreadable while the switch is off");
    }

    [DevSqlFact]
    public async Task No_foreign_key_connects_the_intelligence_tables_to_customer_data()
    {
        using var c = DevDb.Open();
        (await c.ExecuteScalarAsync<int>(@"SELECT COUNT(*) FROM sys.foreign_keys fk WHERE OBJECT_NAME(fk.parent_object_id) LIKE 'ls_intel%' OR OBJECT_NAME(fk.referenced_object_id) LIKE 'ls_intel%'"))
            .Should().Be(0, "no cascade can ever delete CRM data from intelligence or the other way round");
    }

    [DevSqlFact]
    public async Task Search_results_and_contact_enrichment_of_another_organization_get_nothing_by_default_and_never_the_unshareable_sources()
    {
        var a = new IntelligenceService(_store, MsOptions.Create(new IntelOptions()), NullLogger<IntelligenceService>.Instance);
        await a.RecordCompanyAsync(A, D("acme"), "Acme Clinic", "Healthcare", "Ohio", "specialty clinic patient portal", IntelSources.SearchResult, "https://" + D("acme"), "Hiring an integration engineer", default);
        var jane = new AiContactData { FullName = "Jane Doe", JobTitle = "CTO", Email = "jane@" + D("acme"), LinkedInUrl = "https://www.linkedin.com/in/janedoe",
            Provenance = new ContactProvenance { Evidence = "Jane Doe CTO", SourceUrl = "https://" + D("acme") + "/team", EmailStatus = "published", LinkedInStatus = "potential" } };
        await a.RecordContactAsync(A, D("acme"), jane, default);

        // Default configuration: nothing crosses.
        var bDefault = new IntelligenceService(_store, MsOptions.Create(new IntelOptions()), NullLogger<IntelligenceService>.Instance);
        (await bDefault.FindCompaniesAsync(B, "specialty clinic patient portal Ohio", default)).Should().BeEmpty();
        (await bDefault.GetFreshContactsAsync(B, D("acme"), default)).Should().BeEmpty();
        (await bDefault.GetCompanyChannelsAsync(B, D("acme"), default)).Should().BeEmpty();

        // Both switches ON (simulating a future confirmed licence): SerpAPI-derived companies and LinkedIn data still do not cross because their source policy forbids it.
        var on = new IntelOptions { CrossTenantCompanyReuse = true, CrossTenantContactReuse = true };
        var aOn = new IntelligenceService(_store, MsOptions.Create(on), NullLogger<IntelligenceService>.Instance);
        await aOn.RecordCompanyAsync(A, D("acme2"), "Acme Two", "Healthcare", "Ohio", "specialty clinic patient portal", IntelSources.SearchResult, "https://x", null, default);
        await aOn.RecordContactAsync(A, D("acme2"), jane, default);
        var bOn = new IntelligenceService(_store, MsOptions.Create(on), NullLogger<IntelligenceService>.Instance);
        (await bOn.FindCompaniesAsync(B, "specialty clinic patient portal Ohio", default)).Should().BeEmpty("search_result data is org-private until its terms are confirmed");
        var shared = await bOn.GetFreshContactsAsync(B, D("acme2"), default);
        shared.Should().ContainSingle("the person's company-site evidence may be shared once personal-data reuse is on");
        shared[0].Channels.Select(c => c.Kind).Should().BeEquivalentTo(["email"], "the potential LinkedIn profile (search-result sourced) never leaves the organization that found it");
        (await aOn.GetFreshContactsAsync(A, D("acme2"), default)).Single().Channels.Select(c => c.Kind).Should().BeEquivalentTo(["email", "linkedin"]);
    }

    private sealed class Replay : IWebSearchService
    {
        public int Calls;
        public Task<IReadOnlyList<WebSearchResult>> SearchAsync(string query, int maxResults, WebSearchContext? context, CancellationToken ct, bool countAgainstBudget = true, string? providerOverride = null)
        { Interlocked.Increment(ref Calls); return Task.FromResult<IReadOnlyList<WebSearchResult>>([new WebSearchResult { Url = "https://" + D("cached"), Title = "About", Snippet = "about us" }]); }
    }

    [DevSqlFact]
    public async Task Cached_research_is_partitioned_per_organization_until_cross_tenant_caching_is_enabled()
    {
        async Task<int> Run(bool shared)
        {
            var search = new Replay(); var cache = new SqlResearchStore(DevDb.Factory);
            await cache.InvalidateContainingAsync(null, DevDb.Suffix, default);
            var provider = new SerpApiResearchProvider(search, new GlobalInMemory(cache), MsOptions.Create(new ResearchOptions { CrossTenantCache = shared }), NullLogger<SerpApiResearchProvider>.Instance);
            foreach (var org in new[] { A, B })
            {
                using var _ = LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Begin(org, Guid.NewGuid(), "itest", null);
                LeadSphere.Discovery.Function.Billing.DiscoveryBillingScope.Current!.ResearchQueryBudget = 5;
                await provider.SearchAsync("same query itest", null, default);
            }
            return search.Calls;
        }
        (await Run(false)).Should().Be(2, "B never gets A's paid response from the shared cache");
        (await Run(true)).Should().Be(1, "with the switch on (simulation only) B reuses it");
    }

    private sealed class GlobalInMemory(SqlResearchStore inner) : IResearchStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct) => inner.GetAsync(key, ct);
        public Task PutAsync(string key, string kind, Guid? orgId, string json, TimeSpan ttl, CancellationToken ct) => inner.PutAsync(key, kind, orgId, json, ttl, ct);
        public Task<bool> TryTakeGlobalAsync(int h, int m, DateTimeOffset now, CancellationToken ct) => Task.FromResult(true);
        public Task ReturnGlobalAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    }

    [DevSqlFact]
    public async Task Background_jobs_deleting_or_purging_for_one_organization_leave_the_others_intact()
    {
        await _store.UpsertCompanyAsync(Co(D("job"), A), default);
        await _store.UpsertCompanyAsync(Co(D("job"), B), default);
        var retention = new IntelRetentionService(_store, new SqlResearchStore(DevDb.Factory), MsOptions.Create(new IntelOptions()), NullLogger<IntelRetentionService>.Instance);
        await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "company", OrgId = A, Domain = D("job"), Reason = "itest_isolation" }, default);
        await retention.RunAsync(default);
        using var c = DevDb.Open();
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE domain = @D AND org_id = @A", new { D = D("job"), A })).Should().Be(0);
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE domain = @D AND org_id = @B", new { D = D("job"), B })).Should().Be(1);
        await FluentActions.Awaiting(() => retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "organization", Reason = "itest_isolation" }, default)).Should().ThrowAsync<ArgumentException>("an organization-wide deletion can never be issued without naming the organization");
    }

    [Fact]
    public void The_function_exposes_no_http_surface_only_queue_and_timer_triggers()
    {
        var triggers = typeof(SqlIntelStore).Assembly.GetTypes().SelectMany(t => t.GetMethods()).SelectMany(m => m.GetParameters()).SelectMany(p => p.GetCustomAttributes())
            .Where(a => a.GetType().Name.EndsWith("TriggerAttribute")).Select(a => a.GetType().Name).Distinct().ToList();
        triggers.Should().BeEquivalentTo(["ServiceBusTriggerAttribute", "TimerTriggerAttribute"]);
    }
}
