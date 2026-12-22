using System.Data;
using System.Diagnostics;
using Dapper;
using FluentAssertions;
using LeadSphere.Discovery.Function.Intelligence;
using LeadSphere.Discovery.Function.Research;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>Validation of the REAL SQL implementation against LeadsphereDB-dev. One collection: the schema tests drop and recreate the intelligence tables.</summary>
[Collection("devsql")]
public class IntelSqlDevTests : IAsyncLifetime
{
    private static string D(string n) => $"{n}{DevDb.Suffix}";
    private readonly SqlIntelStore _store = new(DevDb.Factory);
    private static readonly Guid OrgA = Guid.NewGuid(), OrgB = Guid.NewGuid();

    public async Task InitializeAsync() { if (DevDb.Available) { await _store.EnsureSchemaAsync(default); await DevDb.CleanAsync(); } }
    public async Task DisposeAsync() { if (DevDb.Available) await DevDb.CleanAsync(); }

    private static IntelCompany Co(string domain, Guid? org, string name = "Acme", DateTimeOffset? at = null, string source = IntelSources.SearchResult)
    {
        var t = at ?? DateTimeOffset.UtcNow;
        return new IntelCompany { Scope = org is null ? IntelScope.Global : IntelScope.Org, OrgId = org, Domain = domain, Name = name, Industry = "Healthcare", Description = "clinic patient portal", SourceType = source,
            SourceUrl = "https://" + domain, FirstSeenAt = t, IdentityVerifiedAt = t, AttributesVerifiedAt = t, ExpiresAt = t.AddDays(180) };
    }

    private static IntelContact Ct(string domain, Guid? org, string name = "Jane Doe", DateTimeOffset? at = null) => new()
    {
        Scope = org is null ? IntelScope.Global : IntelScope.Org, OrgId = org, Domain = domain, FullName = name, Title = "CTO", EvidenceQuote = name + " CTO", EvidenceUrl = "https://" + domain + "/team",
        FirstSeenAt = at ?? DateTimeOffset.UtcNow, VerifiedAt = at ?? DateTimeOffset.UtcNow, ExpiresAt = (at ?? DateTimeOffset.UtcNow).AddDays(365),
        Channels = [new IntelChannel { Kind = "email", Value = $"jane@{domain}", Class = "found", VerifiedAt = DateTimeOffset.UtcNow }],
    };

    private static async Task<int> Count(string table, string where = "1=1", object? p = null) { using var c = DevDb.Open(); return await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM dbo.{table} WHERE {where}", p); }

    // ---------- migrations ----------

    [DevSqlFact]
    public async Task Migrations_are_idempotent_preserve_existing_rows_and_roll_back_cleanly()
    {
        using var c = DevDb.Open();
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE domain NOT LIKE @S", new { S = "%" + DevDb.Suffix })).Should().Be(0, "this test recreates the tables: refuse if real DEV intelligence exists");
        var crmBefore = (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_companies"), await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_contacts"), await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_leads"));

        // Rollback: drops only ls_intel_*.
        await c.ExecuteAsync(Embedded("rollback-intel.sql"));
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'ls_intel%'")).Should().Be(0);
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_companies")).Should().Be(crmBefore.Item1, "rollback never touches CRM data");
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_contacts")).Should().Be(crmBefore.Item2);
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_leads")).Should().Be(crmBefore.Item3);

        // Upgrade path: migration 001 alone (the earlier shape), data in it, then 002.
        var migrations = SqlIntelStore.Migrations;
        migrations.Select(m => m.Name).Should().BeInAscendingOrder(StringComparer.Ordinal);
        await c.ExecuteAsync(migrations[0].Sql);
        var t = DateTimeOffset.UtcNow;
        await c.ExecuteAsync(@"INSERT dbo.ls_intel_companies (id, scope, org_id, domain, name, source_type, first_seen_at, identity_verified_at, attributes_verified_at, expires_at)
            VALUES (NEWID(), 'org', @Org, @Domain, 'Pre-existing', 'search_result', @T, @T, @T, @E);", new { Org = OrgA, Domain = D("pre"), T = t, E = t.AddDays(30) });
        await c.ExecuteAsync(@"INSERT dbo.ls_intel_contacts (id, scope, org_id, domain, full_name, evidence_quote, evidence_url, source_type, first_seen_at, verified_at, expires_at)
            VALUES (NEWID(), 'org', @Org, @Domain, 'Pre Existing', 'q', 'https://x', 'company_site', @T, @T, @E);", new { Org = OrgA, Domain = D("pre"), T = t, E = t.AddDays(30) });
        for (var i = 0; i < 2; i++)   // legacy duplicates the old delete+insert upsert could leave behind
            await c.ExecuteAsync("INSERT dbo.ls_intel_signals (scope, org_id, domain, summary, evidence_url, observed_at, valid_until) VALUES ('org', @Org, @Domain, 'hiring', 'https://x', @T, @E)", new { Org = OrgA, Domain = D("pre"), T = t.AddMinutes(i), E = t.AddDays(30) });
        foreach (var m in migrations.Skip(1)) await c.ExecuteAsync(m.Sql);
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_signals WHERE domain = @D", new { D = D("pre") })).Should().Be(1, "migration 004 collapses legacy duplicates before the unique key");
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE name = 'Pre-existing'")).Should().Be(1, "existing rows survive the upgrade");
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_contacts WHERE full_name = 'Pre Existing'")).Should().Be(1);

        var shape = async () => (await c.QueryAsync<string>("SELECT o.name + ':' + CAST(COUNT(*) AS varchar) FROM sys.objects o LEFT JOIN sys.indexes i ON i.object_id = o.object_id WHERE o.name LIKE 'ls_intel%' AND o.type = 'U' GROUP BY o.name ORDER BY o.name")).ToList();
        var after1 = await shape();
        for (var i = 0; i < 3; i++) foreach (var m in migrations) await c.ExecuteAsync(m.Sql);   // idempotent, any number of times
        (await shape()).Should().Equal(after1);
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE name = 'Pre-existing'")).Should().Be(1);
        after1.Should().HaveCount(6).And.Contain(x => x.StartsWith("ls_intel_audit")).And.Contain(x => x.StartsWith("ls_intel_suppressions")).And.Contain(x => x.StartsWith("ls_intel_deletion_requests"));

        // Concurrent first use from several workers (application lock): no failure, schema complete.
        await c.ExecuteAsync(Embedded("rollback-intel.sql"));
        var stores = Enumerable.Range(0, 8).Select(_ => new SqlIntelStore(DevDb.Factory)).ToArray();
        await Task.WhenAll(stores.Select(s => s.EnsureSchemaAsync(default)));
        (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'ls_intel%'")).Should().Be(6);
    }

    private static string Embedded(string suffix)
    {
        var asm = typeof(SqlIntelStore).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var r = new StreamReader(asm.GetManifestResourceStream(name)!); return r.ReadToEnd();
    }

    // ---------- upserts, provenance, normalization, duplicates ----------

    [DevSqlFact]
    public async Task Company_upsert_inserts_updates_keeps_identity_and_first_seen_and_stores_provenance()
    {
        var first = Co(D("acme"), OrgA, "Acme", DateTimeOffset.UtcNow.AddDays(-10));
        await _store.UpsertCompanyAsync(first, default);
        var second = Co(D("acme"), OrgA, "Acme Renamed", DateTimeOffset.UtcNow, IntelSources.CompanySite);
        await _store.UpsertCompanyAsync(second, default);
        using var c = DevDb.Open();
        var rows = (await c.QueryAsync("SELECT * FROM dbo.ls_intel_companies WHERE domain = @D", new { D = D("acme") })).ToList();
        rows.Should().HaveCount(1);
        ((string)rows[0].name).Should().Be("Acme Renamed");
        ((string)rows[0].source_type).Should().Be(IntelSources.CompanySite, "provenance follows the latest evidence");
        ((string)rows[0].source_url).Should().Be("https://" + D("acme"));
        ((DateTimeOffset)rows[0].first_seen_at).Should().BeCloseTo(first.FirstSeenAt, TimeSpan.FromSeconds(2), "first_seen is never overwritten");
        ((Guid)rows[0].id).Should().Be(first.Id);
    }

    [DevSqlFact]
    public async Task Domains_are_normalized_by_the_store_and_the_database_rejects_non_canonical_ones()
    {
        await _store.UpsertCompanyAsync(Co("HTTPS://WWW.Norm" + DevDb.Suffix.ToUpperInvariant() + ":443/About?x=1", OrgA), default);
        await _store.UpsertCompanyAsync(Co("norm" + DevDb.Suffix + ".", OrgA), default);
        (await Count("ls_intel_companies", "domain = @D", new { D = D("norm") })).Should().Be(1, "all spellings collapse to one identity");
        using var c = DevDb.Open();
        foreach (var bad in new[] { "UPPER" + DevDb.Suffix, "www.bad" + DevDb.Suffix, "bad" + DevDb.Suffix + "/path", "user@bad" + DevDb.Suffix })
        {
            var act = async () => await c.ExecuteAsync(@"INSERT dbo.ls_intel_companies (id, scope, org_id, domain, name, source_type, first_seen_at, identity_verified_at, attributes_verified_at, expires_at)
                VALUES (NEWID(), 'org', @Org, @D, 'x', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());", new { Org = OrgA, D = bad });
            (await act.Should().ThrowAsync<SqlException>(bad)).Which.Message.Should().Contain("CK_ls_intel_companies_domain");
        }
    }

    [DevSqlFact]
    public async Task Constraints_prevent_duplicates_and_inconsistent_scope()
    {
        await _store.UpsertCompanyAsync(Co(D("dup"), OrgA), default);
        using var c = DevDb.Open();
        const string ins = @"INSERT dbo.ls_intel_companies (id, scope, org_id, domain, name, source_type, first_seen_at, identity_verified_at, attributes_verified_at, expires_at)
            VALUES (NEWID(), @Scope, @Org, @D, 'x', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());";
        (await FluentActions.Awaiting(() => c.ExecuteAsync(ins, new { Scope = "org", Org = (Guid?)OrgA, D = D("dup") })).Should().ThrowAsync<SqlException>()).Which.Message.Should().Contain("UX_ls_intel_companies");
        (await FluentActions.Awaiting(() => c.ExecuteAsync(ins, new { Scope = "org", Org = (Guid?)null, D = D("noorg") })).Should().ThrowAsync<SqlException>()).Which.Message.Should().Contain("CK_ls_intel_companies_scope");
        (await FluentActions.Awaiting(() => c.ExecuteAsync(ins, new { Scope = "global", Org = (Guid?)OrgA, D = D("globorg") })).Should().ThrowAsync<SqlException>()).Which.Message.Should().Contain("CK_ls_intel_companies_scope");
        await c.ExecuteAsync(ins, new { Scope = "org", Org = (Guid?)OrgB, D = D("dup") }); // same domain, other organization: allowed
        await _store.UpsertContactAsync(Ct(D("dup"), OrgA, "Jane Doe"), default);
        await _store.UpsertContactAsync(Ct(D("dup"), OrgA, "jane doe"), default);
        (await Count("ls_intel_contacts", "domain = @D", new { D = D("dup") })).Should().Be(1, "names collapse case-insensitively");
    }

    [DevSqlFact]
    public async Task Contacts_round_trip_with_channels_and_provenance_and_only_for_their_scope()
    {
        var ct = Ct(D("rt"), OrgA);
        ct.Channels.Add(new IntelChannel { Kind = "linkedin", Value = "https://www.linkedin.com/in/jd", Class = "potential", SourceType = IntelSources.LinkedInSearchResult, VerifiedAt = DateTimeOffset.UtcNow });
        await _store.UpsertContactAsync(ct, default);
        var mine = await _store.GetContactsAsync(OrgA, false, D("rt"), default);
        mine.Should().ContainSingle().Which.Channels.Select(x => x.SourceType).Should().BeEquivalentTo([IntelSources.CompanySite, IntelSources.LinkedInSearchResult]);
        mine[0].EvidenceUrl.Should().Be("https://" + D("rt") + "/team");
        (await _store.GetContactsAsync(OrgB, true, D("rt"), default)).Should().BeEmpty("another organization never sees it, even with global reads on");
    }

    // ---------- concurrency and transactions ----------

    [DevSqlFact]
    public async Task Concurrent_merges_never_duplicate_deadlock_or_lose_the_row()
    {
        var errors = new List<Exception>();
        var gate = new SemaphoreSlim(8);   // the DEV database is Basic (5 DTU, 30 concurrent requests): 8 simultaneous writers on the same keys is real contention without exhausting its throughput
        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            await gate.WaitAsync();
            try
            {
                var s = new SqlIntelStore(DevDb.Factory);
                await s.UpsertCompanyAsync(Co(D("race"), OrgA, "Writer " + i), default);
                await s.UpsertContactAsync(Ct(D("race"), OrgA, "Jane Doe"), default);
                await s.UpsertSignalAsync(new IntelSignal { Domain = D("race"), Summary = "hiring", EvidenceUrl = "https://x", ObservedAt = DateTimeOffset.UtcNow, ValidUntil = DateTimeOffset.UtcNow.AddDays(30), Scope = IntelScope.Org, OrgId = OrgA }, default);
                await s.UpsertCompanyAsync(Co(D("race" + (i % 4)), (i / 4) % 2 == 0 ? OrgA : OrgB), default);
            }
            catch (Exception e) { lock (errors) errors.Add(e); }
            finally { gate.Release(); }
        })));
        errors.Should().BeEmpty(string.Join("; ", errors.Select(e => e.Message).Distinct()));
        (await Count("ls_intel_companies", "domain = @D", new { D = D("race") })).Should().Be(1);
        (await Count("ls_intel_contacts", "domain = @D", new { D = D("race") })).Should().Be(1);
        (await Count("ls_intel_signals", "domain = @D", new { D = D("race") })).Should().Be(1, "signal upsert is delete+insert on its key and must not leave duplicates");
        (await Count("ls_intel_companies", "domain LIKE @D", new { D = "race_" + DevDb.Suffix })).Should().Be(8);
    }

    [DevSqlFact]
    public async Task A_failure_in_the_middle_of_a_deletion_rolls_everything_back()
    {
        await _store.UpsertCompanyAsync(Co(D("tx"), OrgA), default);
        await _store.UpsertContactAsync(Ct(D("tx"), OrgA), default);
        var bad = new IntelDeletionRequest { Kind = "company", OrgId = OrgA, Domain = D("tx"), Suppress = true, Reason = new string('x', 60) }; // reason varchar(40): the suppression insert fails AFTER the deletes ran
        await FluentActions.Awaiting(() => _store.ApplyDeletionAsync(bad, 0, DateTimeOffset.UtcNow, default)).Should().ThrowAsync<SqlException>();
        (await Count("ls_intel_companies", "domain = @D", new { D = D("tx") })).Should().Be(1, "the delete was rolled back");
        (await Count("ls_intel_contacts", "domain = @D", new { D = D("tx") })).Should().Be(1);
        (await Count("ls_intel_deletion_requests", "id = @I", new { I = bad.Id })).Should().Be(0, "no half-recorded request");
        (await Count("ls_intel_audit", "request_id = @I", new { I = bad.Id })).Should().Be(0);
    }

    // ---------- retention ----------

    [DevSqlFact]
    public async Task Purge_removes_expired_and_over_retention_rows_in_batches_is_idempotent_and_spares_everything_else()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, 250).Select(i => Co(D("old" + i), OrgA, at: now.AddDays(-400))).ToList();
        foreach (var r in rows) r.ExpiresAt = now.AddDays(-1);
        foreach (var r in rows) await _store.UpsertCompanyAsync(r, default);
        var shortRetention = Co(D("shortret"), OrgA, at: now.AddDays(-40), source: IntelSources.SearchResult); shortRetention.ExpiresAt = now.AddDays(100);
        var keep = Co(D("keep"), OrgA, at: now);
        var keepOther = Co(D("keep"), OrgB, at: now);
        await _store.UpsertCompanyAsync(shortRetention, default); await _store.UpsertCompanyAsync(keep, default); await _store.UpsertCompanyAsync(keepOther, default);
        await _store.UpsertContactAsync(Ct(D("keep"), OrgA), default);
        await _store.UpsertSignalAsync(new IntelSignal { Domain = D("keep"), Summary = "expired", EvidenceUrl = "https://x", ObservedAt = now.AddDays(-60), ValidUntil = now.AddDays(-30), Scope = IntelScope.Org, OrgId = OrgA }, default);

        var policy = new Dictionary<string, int> { [IntelSources.SearchResult] = 30, [IntelSources.CompanySite] = 365 };   // search_result retention shortened to 30 days after rows were stored
        var first = await _store.PurgeAsync(now, policy, 730, 100, default);   // batch of 100 for 251 company rows -> loops
        first.Companies.Should().Be(251);
        first.Signals.Should().Be(1);
        (await Count("ls_intel_companies", "domain LIKE @D", new { D = "%" + DevDb.Suffix })).Should().Be(2, "only the two live rows (one per organization) remain");
        (await Count("ls_intel_contacts", "domain = @D", new { D = D("keep") })).Should().Be(1);
        (await _store.PurgeAsync(now, policy, 730, 100, default)).Total.Should().Be(0, "second run removes nothing");
    }

    [DevSqlFact]
    public async Task Deletion_requests_remove_only_the_requested_intelligence_never_crm_and_never_come_back()
    {
        var domain = D("gdpr");
        using var c = DevDb.Open();
        await c.ExecuteAsync("INSERT dbo.ls_companies (org_id, name, domain) VALUES (@Org, 'CRM copy', @D)", new { Org = OrgA, D = domain });
        var crm = await Count("ls_companies", "domain = @D", new { D = domain });
        var intel = new IntelligenceService(_store, Microsoft.Extensions.Options.Options.Create(new IntelOptions { CrossTenantCompanyReuse = true, CrossTenantContactReuse = true, Sources = { [IntelSources.SearchResult] = new SourcePolicy { ReuseCrossTenant = true, RetentionDays = 180 } } }), NullLogger<IntelligenceService>.Instance);
        var intelOrg = new IntelligenceService(_store, Microsoft.Extensions.Options.Options.Create(new IntelOptions()), NullLogger<IntelligenceService>.Instance);   // default configuration: org-scoped
        var cache = new SqlResearchStore(DevDb.Factory);
        var retention = new IntelRetentionService(_store, cache, Microsoft.Extensions.Options.Options.Create(new IntelOptions()), NullLogger<IntelRetentionService>.Instance);

        async Task Seed()
        {
            foreach (var org in new Guid?[] { OrgA, OrgB, null })
            {
                await _store.UpsertCompanyAsync(Co(domain, org), default);
                await _store.UpsertContactAsync(Ct(domain, org, "Jane Doe"), default);
                await _store.UpsertContactAsync(Ct(domain, org, "John Roe"), default);
            }
        }
        await Seed();
        await cache.PutAsync("itest-a", "serp", OrgA, "[{\"Url\":\"https://" + domain + "/x\"}]", TimeSpan.FromDays(1), default);
        await cache.PutAsync("itest-b", "serp", OrgB, "[{\"Url\":\"https://other.example/x\"}]", TimeSpan.FromDays(1), default);

        // 1) customer deletes the company from CRM: only its own intelligence copy goes; no suppression.
        var id1 = await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "company", OrgId = OrgA, Domain = "WWW." + domain, Reason = "itest_crm_delete" }, default);
        (await Count("ls_intel_companies", "domain = @D", new { D = domain })).Should().Be(3, "nothing happens before the job runs");
        var report = await retention.RunAsync(default);
        report.DeletionsProcessed.Should().BeGreaterThanOrEqualTo(1);
        (await Count("ls_intel_companies", "domain = @D AND org_id = @O", new { D = domain, O = OrgA })).Should().Be(0);
        (await Count("ls_intel_contacts", "domain = @D AND org_id = @O", new { D = domain, O = OrgA })).Should().Be(0);
        (await Count("ls_intel_companies", "domain = @D", new { D = domain })).Should().Be(2, "other organization's copy and the shared copy remain");
        (await Count("ls_companies", "domain = @D", new { D = domain })).Should().Be(crm, "the customer's CRM data is never touched by intelligence deletion");
        (await Count("ls_research_cache", "cache_key = 'itest-a'")).Should().Be(0, "cached research mentioning the company was invalidated");
        (await Count("ls_research_cache", "cache_key = 'itest-b'")).Should().Be(1, "unrelated cache untouched");
        await intelOrg.RecordCompanyAsync(OrgA, domain, "Acme", null, null, null, IntelSources.SearchResult, "https://x", null, default);
        (await Count("ls_intel_companies", "domain = @D AND org_id = @O", new { D = domain, O = OrgA })).Should().Be(1, "without suppression discovery can record it again");

        // 2) data-subject erasure of one person everywhere (all scopes) with suppression.
        await Seed();
        await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "contact", Domain = domain, ContactName = "Jane Doe", Suppress = true, Reason = "itest_data_subject" }, default);
        await retention.RunAsync(default);
        (await Count("ls_intel_contacts", "domain = @D AND full_name = 'Jane Doe'", new { D = domain })).Should().Be(0, "erased from org A, org B and the shared scope");
        (await Count("ls_intel_contacts", "domain = @D AND full_name = 'John Roe'", new { D = domain })).Should().Be(3, "other people at the company untouched");
        var jane = new Function.Models.AiContactData { FullName = "jane doe", JobTitle = "CTO", Provenance = new Function.Models.ContactProvenance { Evidence = "Jane Doe CTO", SourceUrl = "https://x", EmailStatus = "unavailable" } };
        await intel.RecordContactAsync(OrgB, domain, jane, default);
        (await Count("ls_intel_contacts", "domain = @D AND full_name = 'jane doe'", new { D = domain })).Should().Be(0, "the erased person is not immediately re-introduced");
        using (var chk = DevDb.Open()) (await chk.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_suppressions WHERE contact_key = @K AND domain = @D", new { K = IntelNormalizer.ContactHash("Jane Doe"), D = domain })).Should().Be(1, "suppression keeps a hash, not the name");

        // 3) company opt-out everywhere.
        await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "company", Domain = domain, Suppress = true, Reason = "itest_company_optout" }, default);
        await retention.RunAsync(default);
        (await Count("ls_intel_companies", "domain = @D", new { D = domain })).Should().Be(0);
        (await Count("ls_intel_contacts", "domain = @D", new { D = domain })).Should().Be(0);
        await intelOrg.RecordCompanyAsync(OrgB, domain, "Acme", null, null, null, IntelSources.SearchResult, "https://x", null, default);
        await intel.RecordCompanyAsync(OrgB, domain, "Acme", null, null, null, IntelSources.SearchResult, "https://x", null, default);
        (await Count("ls_intel_companies", "domain = @D", new { D = domain })).Should().Be(0, "an opted-out company is not recorded again for any organization");

        // 4) organization closure removes only that organization's intelligence.
        await _store.UpsertCompanyAsync(Co(D("orgclose"), OrgA), default); await _store.UpsertCompanyAsync(Co(D("orgclose"), OrgB), default);
        await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "organization", OrgId = OrgA, Reason = "itest_account_closed" }, default);
        await retention.RunAsync(default);
        (await Count("ls_intel_companies", "domain = @D", new { D = D("orgclose") })).Should().Be(1);
        (await Count("ls_companies", "domain = @D", new { D = domain })).Should().Be(crm, "CRM still untouched after an organization deletion");

        // Auditability: every step is recorded; the person's name is not.
        var audit = await _store.GetAuditAsync(DateTimeOffset.UtcNow.AddHours(-1), default);
        audit.Where(a => a.Domain == domain).Select(a => a.Action).Should().Contain(["deletion_requested", "deletion"]);
        audit.Single(a => a.Kind == "contact" && a.Action == "deletion").ContactHash.Should().Be(IntelNormalizer.ContactHash("Jane Doe"));
        audit.Should().NotContain(a => (a.Details ?? "").Contains("Jane"));
        (await Count("ls_intel_deletion_requests", "contact_name IS NOT NULL AND domain = @D", new { D = domain })).Should().Be(0, "the name is cleared once the request is done");

        // Idempotency: repeating a processed request changes nothing and writes no new deletion audit.
        var before = (await _store.GetAuditAsync(DateTimeOffset.UtcNow.AddHours(-1), default)).Count(a => a.Action == "deletion");
        var replay = await _store.ApplyDeletionAsync(new IntelDeletionRequest { Id = id1, Kind = "company", OrgId = OrgA, Domain = domain, Reason = "itest_crm_delete" }, 0, DateTimeOffset.UtcNow, default);
        replay.Action.Should().Be("deletion_repeat");
        (await _store.GetAuditAsync(DateTimeOffset.UtcNow.AddHours(-1), default)).Count(a => a.Action == "deletion").Should().Be(before);
        (await retention.RunAsync(default)).DeletionsProcessed.Should().Be(0);
    }

    [DevSqlFact]
    public async Task Two_workers_never_claim_the_same_deletion_request()
    {
        var retention = new IntelRetentionService(_store, new SqlResearchStore(DevDb.Factory), Microsoft.Extensions.Options.Options.Create(new IntelOptions()), NullLogger<IntelRetentionService>.Instance);
        for (var i = 0; i < 20; i++) await retention.RequestDeletionAsync(new IntelDeletionRequest { Kind = "company", OrgId = OrgA, Domain = D("claim" + i), Reason = "itest_claim" }, default);
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => new SqlIntelStore(DevDb.Factory).ClaimDeletionsAsync(10, DateTimeOffset.UtcNow, default))));
        var ids = claims.SelectMany(c => c.Select(r => r.Id)).ToList();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().HaveCount(20);
    }

    [DevSqlFact]
    public async Task Cache_retention_purges_expired_entries_and_org_deletion_clears_the_partition()
    {
        var cache = new SqlResearchStore(DevDb.Factory);
        await cache.PutAsync("itest-exp", "serp", OrgA, "[]", TimeSpan.FromMilliseconds(1), default);
        await cache.PutAsync("itest-live", "serp", OrgA, "[]", TimeSpan.FromDays(1), default);
        await Task.Delay(50);
        (await cache.PurgeExpiredAsync(DateTimeOffset.UtcNow, default)).Should().BeGreaterThanOrEqualTo(1);
        (await Count("ls_research_cache", "cache_key = 'itest-exp'")).Should().Be(0);
        (await cache.InvalidateOrgAsync(OrgA, default)).Should().BeGreaterThanOrEqualTo(1);
        (await Count("ls_research_cache", "cache_key = 'itest-live'")).Should().Be(0);
        // The cache MERGE is race-safe too.
        var errors = new List<Exception>();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(async () => { try { await new SqlResearchStore(DevDb.Factory).PutAsync("itest-same", "serp", OrgA, "[" + i + "]", TimeSpan.FromDays(1), default); } catch (Exception e) { lock (errors) errors.Add(e); } })));
        errors.Should().BeEmpty();
        (await Count("ls_research_cache", "cache_key = 'itest-same'")).Should().Be(1);
    }

    // ---------- performance and index effectiveness ----------

    [DevSqlFact]
    public async Task Queries_use_indexes_and_stay_fast_on_a_populated_table()
    {
        var orgs = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();   // 40 tenants; the DEV database is log-rate governed, so the volume is modest and the assertions are about page reads, not wall time
        var table = new DataTable();
        foreach (var col in new[] { ("id", typeof(Guid)), ("scope", typeof(string)), ("org_id", typeof(Guid)), ("domain", typeof(string)), ("name", typeof(string)), ("industry", typeof(string)), ("description", typeof(string)), ("source_type", typeof(string)),
                     ("first_seen_at", typeof(DateTimeOffset)), ("identity_verified_at", typeof(DateTimeOffset)), ("attributes_verified_at", typeof(DateTimeOffset)), ("expires_at", typeof(DateTimeOffset)), ("status", typeof(string)) })
            table.Columns.Add(col.Item1, col.Item2);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 8_000; i++)
            table.Rows.Add(Guid.NewGuid(), "org", orgs[i % 40], $"perf{i}{DevDb.Suffix}", "Company " + i, i % 3 == 0 ? "Healthcare" : "Logistics", i % 5 == 0 ? "clinic patient portal ehr" : "warehouse automation software", "search_result", now, now, now, now.AddDays(180), "active");
        using (var bulk = new SqlBulkCopy(DevDb.Connection) { DestinationTableName = "dbo.ls_intel_companies", BatchSize = 2000, BulkCopyTimeout = 300 })
        {
            foreach (DataColumn col in table.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
            await bulk.WriteToServerAsync(table);
        }
        using var c = DevDb.Open();
        var total = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.ls_intel_companies");
        total.Should().BeGreaterThanOrEqualTo(8_000);

        // Search for one organization: elapsed and logical reads relative to the whole table.
        var sw = Stopwatch.StartNew();
        var found = await _store.SearchCompaniesAsync(orgs[0], false, ["clinic", "patient", "healthcare"], 2, 80, default);
        sw.Stop();
        found.Should().NotBeEmpty().And.OnlyContain(x => x.OrgId == orgs[0]);
        sw.ElapsedMilliseconds.Should().BeLessThan(8000, "DEV is an Azure SQL Basic (5 DTU) database; the page-read assertions below are the real index checks");

        // The statement the store runs: the org partition is walked through the covering index, not by scanning every tenant's rows.
        const string orgQuery = "SELECT id FROM dbo.ls_intel_companies WHERE scope = 'org' AND org_key = @O AND status = 'active' AND expires_at > SYSUTCDATETIME() AND (name + ' ' + domain + ' ' + ISNULL(industry,'') + ' ' + ISNULL(description,'')) LIKE '%clinic%'";
        var reads = await LogicalReads(c, orgQuery, new { O = orgs[0] });
        var scanReads = await LogicalReads(c, "SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE (name + ' ' + description) LIKE '%clinic%'", null);
        reads.Should().BeLessThan(scanReads / 4, "one organization's partition costs a fraction of scanning every tenant's rows");
        var use = await IndexUse(c, "IX_ls_intel_companies_search", orgQuery, new { O = orgs[0] });
        use.Seeks.Should().BeGreaterThan(0, "the covering index is entered by a seek on (scope, org_key)");

        // Contact lookup by domain is a seek.
        await _store.UpsertContactAsync(Ct($"perf7{DevDb.Suffix}", orgs[7]), default);
        var contactReads = await LogicalReads(c, "SELECT * FROM dbo.ls_intel_contacts WHERE domain = @D AND expires_at > SYSUTCDATETIME() AND ((scope = 'org' AND org_id = @O) OR (scope = 'global' AND 0 = 1))", new { D = $"perf7{DevDb.Suffix}", O = orgs[7] });
        contactReads.Should().BeLessThan(30);
        // Retention expiry scan uses the expiry index.
        var purgeReads = await LogicalReads(c, "SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE expires_at <= @N", new { N = now.AddDays(-1) });
        purgeReads.Should().BeLessThan(scanReads / 4);
        (await IndexUse(c, "IX_ls_intel_companies_expiry", "SELECT COUNT(*) FROM dbo.ls_intel_companies WHERE expires_at <= @N", new { N = now.AddDays(-1) })).Seeks.Should().BeGreaterThan(0);
    }

    /// <summary>How many index seeks the engine recorded on a given index while the query ran (sys.dm_db_index_usage_stats).</summary>
    private static async Task<(long Seeks, long Scans)> IndexUse(SqlConnection c, string index, string sql, object? p)
    {
        const string q = "SELECT ISNULL(SUM(user_seeks), 0) AS Seeks, ISNULL(SUM(user_scans), 0) AS Scans FROM sys.dm_db_index_usage_stats u JOIN sys.indexes i ON i.object_id = u.object_id AND i.index_id = u.index_id WHERE u.database_id = DB_ID() AND i.name = @N";
        var before = await c.QuerySingleAsync<(long Seeks, long Scans)>(q, new { N = index });
        await c.QueryAsync(sql, p);
        var after = await c.QuerySingleAsync<(long Seeks, long Scans)>(q, new { N = index });
        return (after.Seeks - before.Seeks, after.Scans - before.Scans);
    }

    private static async Task<long> LogicalReads(SqlConnection c, string sql, object? p)
    {
        long reads = 0;
        void Handler(object _, SqlInfoMessageEventArgs e) { foreach (SqlError err in e.Errors) foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(err.Message, @"logical reads (\d+)")) reads += long.Parse(m.Groups[1].Value); }
        c.InfoMessage += Handler;
        await c.ExecuteAsync("SET STATISTICS IO ON");
        await c.QueryAsync(sql, p);
        await c.ExecuteAsync("SET STATISTICS IO OFF");
        c.InfoMessage -= Handler;
        return reads;
    }
}

[CollectionDefinition("devsql", DisableParallelization = true)]
public class DevSqlCollection { }
