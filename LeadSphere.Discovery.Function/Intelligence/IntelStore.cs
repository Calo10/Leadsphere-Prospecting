using System.Data;
using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;

namespace LeadSphere.Discovery.Function.Intelligence;

/// <summary>Storage of the intelligence layer. Visibility is decided HERE, in every query: a row is visible to an organization only if it is its own (org scope) or global and global reads are enabled.</summary>
public interface IIntelStore
{
    Task UpsertCompanyAsync(IntelCompany company, CancellationToken ct);
    Task<IReadOnlyList<IntelCompany>> SearchCompaniesAsync(Guid orgId, bool includeGlobal, IReadOnlyCollection<string> terms, int minMatches, int limit, CancellationToken ct);
    /// <summary>The company's own site was read just now: its identity and attributes are re-verified without any provider request.</summary>
    Task TouchCompanyAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken ct);
    Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct);
    Task UpsertContactAsync(IntelContact contact, CancellationToken ct);
    Task<IReadOnlyList<IntelContact>> GetContactsAsync(Guid orgId, bool includeGlobal, string domain, CancellationToken ct);
    Task UpsertSignalAsync(IntelSignal signal, CancellationToken ct);
    Task<IReadOnlyList<IntelSignal>> GetSignalsAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, CancellationToken ct);
    /// <summary>Creates the additive tables when missing (idempotent). Called lazily by the SQL store and by the migration scripts' twin.</summary>
    Task EnsureSchemaAsync(CancellationToken ct);
    /// <summary>
    /// Retention: removes rows whose expiry has passed OR that outlived their source's retention (a shortened policy applies to rows already stored),
    /// in batches. Idempotent. Never touches anything outside the intelligence tables.
    /// </summary>
    Task<PurgeResult> PurgeAsync(DateTimeOffset now, IReadOnlyDictionary<string, int> retentionDaysBySource, int auditRetentionDays, int batchSize, CancellationToken ct);
    /// <summary>True when the organization (or everyone) asked for this company/contact not to be recorded again.</summary>
    Task<bool> IsSuppressedAsync(Guid orgId, string domain, string? contactName, CancellationToken ct);
    Task EnqueueDeletionAsync(IntelDeletionRequest request, CancellationToken ct);
    /// <summary>Atomically claims pending (or abandoned) requests so two workers never process the same one.</summary>
    Task<IReadOnlyList<IntelDeletionRequest>> ClaimDeletionsAsync(int max, DateTimeOffset now, CancellationToken ct);
    /// <summary>Removes the data, records the suppression and the audit row, and completes the request in ONE transaction. Safe to repeat.</summary>
    Task<IntelAudit> ApplyDeletionAsync(IntelDeletionRequest request, int cacheRowsInvalidated, DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<IntelAudit>> GetAuditAsync(DateTimeOffset since, CancellationToken ct);
    Task WriteAuditAsync(IntelAudit audit, CancellationToken ct);
}

public static class IntelNormalizer
{
    /// <summary>Canonical identity of a company: lower-case host without scheme, credentials, port, path, leading "www." or trailing dot.</summary>
    public static string Domain(string? value)
    {
        var d = (value ?? "").Trim().ToLowerInvariant();
        var scheme = d.IndexOf("://", StringComparison.Ordinal); if (scheme >= 0) d = d[(scheme + 3)..];
        var cut = d.IndexOfAny(['/', '?', '#']); if (cut >= 0) d = d[..cut];
        var at = d.LastIndexOf('@'); if (at >= 0) d = d[(at + 1)..];
        var colon = d.IndexOf(':'); if (colon >= 0) d = d[..colon];
        d = d.TrimEnd('.');
        return d.StartsWith("www.", StringComparison.Ordinal) ? d[4..] : d;
    }

    public static string ContactHash(string? name) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(IntelDeletionRequest.ContactKey(name))))[..16].ToLowerInvariant();
}

public sealed class InMemoryIntelStore : IIntelStore
{
    private readonly object _l = new();
    public readonly List<IntelCompany> Companies = [];
    public readonly List<IntelContact> Contacts = [];
    public readonly List<IntelSignal> Signals = [];

    private static bool Visible(IntelScope scope, Guid? owner, Guid orgId, bool includeGlobal) => scope == IntelScope.Org ? owner == orgId : includeGlobal;

    public Task UpsertCompanyAsync(IntelCompany c, CancellationToken ct)
    {
        c.Domain = IntelNormalizer.Domain(c.Domain);
        lock (_l)
        {
            var existing = Companies.FirstOrDefault(x => x.Scope == c.Scope && x.OrgId == c.OrgId && x.Domain == c.Domain);
            if (existing is null) { Companies.Add(c); return Task.CompletedTask; }
            c.Id = existing.Id; c.FirstSeenAt = existing.FirstSeenAt; c.Channels = existing.Channels;
            Companies[Companies.IndexOf(existing)] = c;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IntelCompany>> SearchCompaniesAsync(Guid orgId, bool includeGlobal, IReadOnlyCollection<string> terms, int minMatches, int limit, CancellationToken ct)
    {
        lock (_l)
        {
            var now = DateTimeOffset.UtcNow;
            var hits = Companies.Where(c => Visible(c.Scope, c.OrgId, orgId, includeGlobal) && c.ExpiresAt > now && c.Status == "active")
                .Select(c => (c, n: Matches(c, terms))).Where(x => x.n >= minMatches).OrderByDescending(x => x.n).Take(limit).Select(x => x.c).ToList();
            return Task.FromResult<IReadOnlyList<IntelCompany>>(hits);
        }
    }

    internal static int Matches(IntelCompany c, IReadOnlyCollection<string> terms)
    {
        var text = ($"{c.Name} {c.Domain} {c.Industry} {c.Description} {c.Location} {c.SizeHint}").ToLowerInvariant();
        return terms.Count(t => text.Contains(t, StringComparison.Ordinal));
    }

    public Task TouchCompanyAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken ct)
    {
        domain = IntelNormalizer.Domain(domain);
        lock (_l) foreach (var c in Companies.Where(c => c.Domain == domain && Visible(c.Scope, c.OrgId, orgId, includeGlobal))) { c.IdentityVerifiedAt = now; c.AttributesVerifiedAt = now; c.ExpiresAt = expiresAt > c.ExpiresAt ? expiresAt : c.ExpiresAt; }
        return Task.CompletedTask;
    }

    public Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct)
    {
        lock (_l) { var c = Companies.FirstOrDefault(x => x.Scope == scope && x.OrgId == orgId && x.Domain == domain); if (c is not null) c.Channels = channels.ToList(); }
        return Task.CompletedTask;
    }

    public Task UpsertContactAsync(IntelContact c, CancellationToken ct)
    {
        c.Domain = IntelNormalizer.Domain(c.Domain);
        lock (_l)
        {
            var existing = Contacts.FirstOrDefault(x => x.Scope == c.Scope && x.OrgId == c.OrgId && x.Domain == c.Domain && string.Equals(x.FullName, c.FullName, StringComparison.OrdinalIgnoreCase));
            if (existing is null) { Contacts.Add(c); return Task.CompletedTask; }
            c.Id = existing.Id; c.FirstSeenAt = existing.FirstSeenAt;
            Contacts[Contacts.IndexOf(existing)] = c;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IntelContact>> GetContactsAsync(Guid orgId, bool includeGlobal, string domain, CancellationToken ct)
    {
        lock (_l)
        {
            var now = DateTimeOffset.UtcNow;
            // Channels carry their own source: a LinkedIn channel from a search result is dropped from any view that is not its owner's.
            return Task.FromResult<IReadOnlyList<IntelContact>>(Contacts.Where(c => c.Domain == domain && Visible(c.Scope, c.OrgId, orgId, includeGlobal) && c.ExpiresAt > now).ToList());
        }
    }

    public Task UpsertSignalAsync(IntelSignal s, CancellationToken ct)
    {
        lock (_l) { Signals.RemoveAll(x => x.Scope == s.Scope && x.OrgId == s.OrgId && x.Domain == s.Domain && x.Summary == s.Summary); Signals.Add(s); }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IntelSignal>> GetSignalsAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, CancellationToken ct)
    {
        lock (_l) return Task.FromResult<IReadOnlyList<IntelSignal>>(Signals.Where(s => s.Domain == domain && s.ValidUntil > now && Visible(s.Scope, s.OrgId, orgId, includeGlobal)).ToList());
    }

    public readonly List<(Guid? Org, string Domain, string ContactKey)> Suppressions = [];
    public readonly List<IntelDeletionRequest> Requests = [];
    public readonly List<IntelAudit> Audit = [];

    public Task EnsureSchemaAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<PurgeResult> PurgeAsync(DateTimeOffset now, IReadOnlyDictionary<string, int> retention, int auditRetentionDays, int batchSize, CancellationToken ct)
    {
        lock (_l)
        {
            bool Over(string source, DateTimeOffset basis) => retention.TryGetValue(source, out var d) && basis.AddDays(d) <= now;
            var r = new PurgeResult(
                Companies.RemoveAll(c => c.ExpiresAt <= now || Over(c.SourceType, c.IdentityVerifiedAt)),
                Contacts.RemoveAll(c => c.ExpiresAt <= now || Over(c.SourceType, c.VerifiedAt)),
                Signals.RemoveAll(x => x.ValidUntil <= now),
                0, Audit.RemoveAll(a => a.At.AddDays(auditRetentionDays) <= now));
            return Task.FromResult(r);
        }
    }

    public Task<bool> IsSuppressedAsync(Guid orgId, string domain, string? contactName, CancellationToken ct)
    {
        domain = IntelNormalizer.Domain(domain);
        var key = string.IsNullOrWhiteSpace(contactName) ? null : IntelNormalizer.ContactHash(contactName);
        lock (_l) return Task.FromResult(Suppressions.Any(x => x.Domain == domain && (x.Org is null || x.Org == orgId) && (x.ContactKey == "" || x.ContactKey == key)));
    }

    public Task EnqueueDeletionAsync(IntelDeletionRequest r, CancellationToken ct) { lock (_l) Requests.Add(r); return Task.CompletedTask; }

    public Task<IReadOnlyList<IntelDeletionRequest>> ClaimDeletionsAsync(int max, DateTimeOffset now, CancellationToken ct)
    {
        lock (_l)
        {
            var take = Requests.Where(r => r.Status == "pending").Take(max).ToList();
            foreach (var r in take) r.Status = "processing";
            return Task.FromResult<IReadOnlyList<IntelDeletionRequest>>(take);
        }
    }

    public Task<IntelAudit> ApplyDeletionAsync(IntelDeletionRequest r, int cacheRows, DateTimeOffset now, CancellationToken ct)
    {
        lock (_l)
        {
            var domain = r.Domain is null ? null : IntelNormalizer.Domain(r.Domain);
            var key = IntelDeletionRequest.ContactKey(r.ContactName);
            bool Mine(IntelScope scope, Guid? owner) => r.OrgId is null ? r.Kind != "organization" : scope == IntelScope.Org && owner == r.OrgId;
            int companies = 0, contacts = 0, signals = 0;
            if (r.Kind == "organization")
            {
                companies = Companies.RemoveAll(c => c.Scope == IntelScope.Org && c.OrgId == r.OrgId);
                contacts = Contacts.RemoveAll(c => c.Scope == IntelScope.Org && c.OrgId == r.OrgId);
                signals = Signals.RemoveAll(x => x.Scope == IntelScope.Org && x.OrgId == r.OrgId);
                Suppressions.RemoveAll(x => x.Org == r.OrgId);
            }
            else if (r.Kind == "company")
            {
                companies = Companies.RemoveAll(c => c.Domain == domain && Mine(c.Scope, c.OrgId));
                contacts = Contacts.RemoveAll(c => c.Domain == domain && Mine(c.Scope, c.OrgId));
                signals = Signals.RemoveAll(x => x.Domain == domain && Mine(x.Scope, x.OrgId));
            }
            else if (r.Kind == "contact")
                contacts = Contacts.RemoveAll(c => c.Domain == domain && IntelDeletionRequest.ContactKey(c.FullName) == key && Mine(c.Scope, c.OrgId));
            var skey = r.Kind == "contact" ? IntelNormalizer.ContactHash(r.ContactName) : "";
            if (r.Suppress && r.Kind != "organization" && !Suppressions.Contains((r.OrgId, domain!, skey)))
                Suppressions.Add((r.OrgId, domain!, skey));
            var audit = new IntelAudit { Id = Audit.Count + 1, At = now, Action = "deletion", RequestId = r.Id, OrgId = r.OrgId, Kind = r.Kind, Domain = domain,
                ContactHash = r.Kind == "contact" ? IntelNormalizer.ContactHash(r.ContactName) : null, Companies = companies, Contacts = contacts, Signals = signals, CacheRows = cacheRows, Details = r.Reason };
            Audit.Add(audit);
            r.Status = "done";
            return Task.FromResult(audit);
        }
    }

    public Task WriteAuditAsync(IntelAudit a, CancellationToken ct) { lock (_l) { a.Id = Audit.Count + 1; Audit.Add(a); } return Task.CompletedTask; }

    public Task<IReadOnlyList<IntelAudit>> GetAuditAsync(DateTimeOffset since, CancellationToken ct)
    { lock (_l) return Task.FromResult<IReadOnlyList<IntelAudit>>(Audit.Where(a => a.At >= since).ToList()); }
}

/// <summary>SQL implementation on the existing database (additive tables, created on first use like the research cache). Not exercised against a live database in this round.</summary>
public sealed class SqlIntelStore : IIntelStore
{
    private readonly ISqlConnectionFactory _factory;
    private int _ensured;
    public SqlIntelStore(ISqlConnectionFactory factory) => _factory = factory;

    /// <summary>The migrations, embedded from Intelligence/Sql (the same files are the deployable scripts). Applied in order, each idempotent.</summary>
    public static IReadOnlyList<(string Name, string Sql)> Migrations { get; } = LoadMigrations();
    public static string Schema => string.Join("\n", Migrations.Select(m => m.Sql));

    private static List<(string, string)> LoadMigrations()
    {
        var asm = typeof(SqlIntelStore).Assembly;
        return asm.GetManifestResourceNames().Where(n => n.Contains(".Sql.") && n.EndsWith(".sql") && !n.Contains("rollback", StringComparison.OrdinalIgnoreCase)).OrderBy(n => n, StringComparer.Ordinal)
            .Select(n => { using var r = new StreamReader(asm.GetManifestResourceStream(n)!); return (n, r.ReadToEnd()); }).ToList();
    }

    private async Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        if (Volatile.Read(ref _ensured) == 0) { await ApplyMigrationsAsync(c, ct); Volatile.Write(ref _ensured, 1); }
        return c;
    }

    private static async Task ApplyMigrationsAsync(Microsoft.Data.SqlClient.SqlConnection c, CancellationToken ct)
    {
        // Several workers can start together: serialize the (idempotent) DDL with an application lock so none races another's CREATE.
        await using var tx = await c.BeginTransactionAsync(ct);
        var lockResult = await c.ExecuteScalarAsync<int>(new CommandDefinition("DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'ls_intel_migrations', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000; SELECT @r;", transaction: tx, cancellationToken: ct));
        if (lockResult < 0) throw new InvalidOperationException("Could not obtain the intelligence migration lock.");
        foreach (var (_, sql) in Migrations) await c.ExecuteAsync(new CommandDefinition(sql, transaction: tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task EnsureSchemaAsync(CancellationToken ct) { using var db = await OpenAsync(ct); }

    private static string S(IntelScope s) => s == IntelScope.Org ? "org" : "global";

    public Task UpsertCompanyAsync(IntelCompany c, CancellationToken ct) { c.Domain = IntelNormalizer.Domain(c.Domain); return RetryAsync(() => UpsertCompanyOnceAsync(c, ct), ct); }

    private async Task UpsertCompanyOnceAsync(IntelCompany c, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_companies WITH (UPDLOCK, HOLDLOCK) AS t
            USING (SELECT @Scope AS scope, ISNULL(@OrgId, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AS org_key, @Domain AS domain) s
              ON t.scope = s.scope AND t.org_key = s.org_key AND t.domain = s.domain
            WHEN MATCHED THEN UPDATE SET name = @Name, industry = @Industry, location = @Location, size_hint = @SizeHint, description = @Description, source_type = @SourceType,
                 source_url = @SourceUrl, identity_verified_at = @IdentityVerifiedAt, attributes_verified_at = @AttributesVerifiedAt, expires_at = @ExpiresAt, status = @Status
            WHEN NOT MATCHED THEN INSERT (id, scope, org_id, domain, name, industry, location, size_hint, description, source_type, source_url, first_seen_at, identity_verified_at, attributes_verified_at, expires_at, status)
                 VALUES (@Id, @Scope, @OrgId, @Domain, @Name, @Industry, @Location, @SizeHint, @Description, @SourceType, @SourceUrl, @FirstSeenAt, @IdentityVerifiedAt, @AttributesVerifiedAt, @ExpiresAt, @Status);",
            new { c.Id, Scope = S(c.Scope), c.OrgId, c.Domain, c.Name, c.Industry, c.Location, c.SizeHint, c.Description, c.SourceType, c.SourceUrl, c.FirstSeenAt, c.IdentityVerifiedAt, c.AttributesVerifiedAt, c.ExpiresAt, c.Status }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<IntelCompany>> SearchCompaniesAsync(Guid orgId, bool includeGlobal, IReadOnlyCollection<string> terms, int minMatches, int limit, CancellationToken ct)
    {
        if (terms.Count == 0) return [];
        using var db = await OpenAsync(ct);
        var score = string.Join(" + ", terms.Select((_, i) => $"CASE WHEN (name + ' ' + domain + ' ' + ISNULL(industry,'') + ' ' + ISNULL(description,'') + ' ' + ISNULL(location,'') + ' ' + ISNULL(size_hint,'')) LIKE @T{i} THEN 1 ELSE 0 END"));
        var p = new DynamicParameters(); p.Add("Org", orgId); p.Add("Glob", includeGlobal); p.Add("Min", minMatches); p.Add("Limit", limit);
        var i = 0; foreach (var t in terms) p.Add($"T{i++}", "%" + t.Replace("[", "[[]").Replace("%", "[%]") + "%");
        // Score on the covering index first (only id + the searched columns), then fetch full rows for the few that qualify.
        var rows = await db.QueryAsync<IntelCompanyRow>(new CommandDefinition($@"
            SELECT c.* FROM dbo.ls_intel_companies c
            JOIN (SELECT TOP (@Limit) id, matches FROM (SELECT id, ({score}) AS matches FROM dbo.ls_intel_companies
                  WHERE scope = 'org' AND org_key = @Org AND status = 'active' AND expires_at > SYSUTCDATETIME()
                  UNION ALL
                  SELECT id, ({score}) AS matches FROM dbo.ls_intel_companies
                  WHERE @Glob = 1 AND scope = 'global' AND status = 'active' AND expires_at > SYSUTCDATETIME()) x
                  WHERE matches >= @Min ORDER BY matches DESC) t ON t.id = c.id
            ORDER BY t.matches DESC;", p, cancellationToken: ct));
        return rows.Select(r => r.ToModel()).ToList();
    }

    public async Task TouchCompanyAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dbo.ls_intel_companies SET identity_verified_at = @Now, attributes_verified_at = @Now, expires_at = CASE WHEN @Exp > expires_at THEN @Exp ELSE expires_at END
            WHERE domain = @Domain AND ((scope = 'org' AND org_key = @Org) OR (scope = 'global' AND @Glob = 1));",
            new { Now = now, Exp = expiresAt, Domain = IntelNormalizer.Domain(domain), Org = orgId, Glob = includeGlobal }, cancellationToken: ct));
    }

    public async Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dbo.ls_intel_companies SET channels_json = @Json
            WHERE scope = @Scope AND org_key = ISNULL(@OrgId, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AND domain = @Domain;",
            new { Json = System.Text.Json.JsonSerializer.Serialize(channels), Scope = S(scope), OrgId = orgId, Domain = domain }, cancellationToken: ct));
    }

    public Task UpsertContactAsync(IntelContact c, CancellationToken ct) { c.Domain = IntelNormalizer.Domain(c.Domain); return RetryAsync(() => UpsertContactOnceAsync(c, ct), ct); }

    private async Task UpsertContactOnceAsync(IntelContact c, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_contacts WITH (UPDLOCK, HOLDLOCK) AS t
            USING (SELECT @Scope AS scope, ISNULL(@OrgId, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AS org_key, @Domain AS domain, @FullName AS full_name) s
              ON t.scope = s.scope AND t.org_key = s.org_key AND t.domain = s.domain AND t.full_name = s.full_name
            WHEN MATCHED THEN UPDATE SET title = @Title, department = @Department, seniority = @Seniority, location = @Location, evidence_quote = @EvidenceQuote, evidence_url = @EvidenceUrl,
                 source_type = @SourceType, verified_at = @VerifiedAt, expires_at = @ExpiresAt, channels_json = @Channels
            WHEN NOT MATCHED THEN INSERT (id, scope, org_id, domain, full_name, title, department, seniority, location, evidence_quote, evidence_url, source_type, first_seen_at, verified_at, expires_at, channels_json)
                 VALUES (@Id, @Scope, @OrgId, @Domain, @FullName, @Title, @Department, @Seniority, @Location, @EvidenceQuote, @EvidenceUrl, @SourceType, @FirstSeenAt, @VerifiedAt, @ExpiresAt, @Channels);",
            new { c.Id, Scope = S(c.Scope), c.OrgId, c.Domain, c.FullName, c.Title, c.Department, c.Seniority, c.Location, c.EvidenceQuote, c.EvidenceUrl, c.SourceType, c.FirstSeenAt, c.VerifiedAt, c.ExpiresAt, Channels = System.Text.Json.JsonSerializer.Serialize(c.Channels) }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<IntelContact>> GetContactsAsync(Guid orgId, bool includeGlobal, string domain, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<IntelContactRow>(new CommandDefinition(@"
            SELECT * FROM dbo.ls_intel_contacts WHERE domain = @Domain AND expires_at > SYSUTCDATETIME()
              AND ((scope = 'org' AND org_key = @Org) OR (scope = 'global' AND @Glob = 1));", new { Domain = domain, Org = orgId, Glob = includeGlobal }, cancellationToken: ct));
        return rows.Select(r => r.ToModel()).ToList();
    }

    public Task UpsertSignalAsync(IntelSignal s, CancellationToken ct) => RetryAsync(async () =>
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_signals WITH (UPDLOCK, HOLDLOCK) AS t
            USING (SELECT @Scope AS scope, ISNULL(@OrgId, " + ZeroOrg + @") AS org_key, @Domain AS domain, HASHBYTES('SHA2_256', @Summary) AS summary_hash) src
              ON t.scope = src.scope AND t.org_key = src.org_key AND t.domain = src.domain AND t.summary_hash = src.summary_hash
            WHEN MATCHED THEN UPDATE SET evidence_url = @EvidenceUrl, observed_at = @ObservedAt, valid_until = @ValidUntil
            WHEN NOT MATCHED THEN INSERT (scope, org_id, domain, summary, evidence_url, observed_at, valid_until) VALUES (@Scope, @OrgId, @Domain, @Summary, @EvidenceUrl, @ObservedAt, @ValidUntil);",
            new { Scope = S(s.Scope), s.OrgId, Domain = IntelNormalizer.Domain(s.Domain), s.Summary, s.EvidenceUrl, s.ObservedAt, s.ValidUntil }, cancellationToken: ct));
    }, ct);

    /// <summary>Concurrent searches upsert the same keys: SQL Server may pick one as a deadlock victim (1205) or time out on a lock (1222). The statements are idempotent, so they are simply retried.</summary>
    private static async Task RetryAsync(Func<Task> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await work(); return; }
            catch (Microsoft.Data.SqlClient.SqlException ex) when ((ex.Number is 1205 or 1222) && attempt < 5)
            { await Task.Delay(TimeSpan.FromMilliseconds(40 * attempt + Random.Shared.Next(0, 120)), ct); }
        }
    }

    public async Task<IReadOnlyList<IntelSignal>> GetSignalsAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<IntelSignalRow>(new CommandDefinition(@"
            SELECT scope, org_id, domain, summary, evidence_url, observed_at, valid_until FROM dbo.ls_intel_signals
            WHERE domain = @Domain AND valid_until > @Now AND ((scope = 'org' AND org_id = @Org) OR (scope = 'global' AND @Glob = 1));", new { Domain = domain, Now = now, Org = orgId, Glob = includeGlobal }, cancellationToken: ct));
        return rows.Select(r => new IntelSignal { Domain = r.domain, Summary = r.summary, EvidenceUrl = r.evidence_url, ObservedAt = r.observed_at, ValidUntil = r.valid_until, Scope = r.scope == "org" ? IntelScope.Org : IntelScope.Global, OrgId = r.org_id }).ToList();
    }

    private const string ZeroOrg = "CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)";

    public async Task<PurgeResult> PurgeAsync(DateTimeOffset now, IReadOnlyDictionary<string, int> retention, int auditRetentionDays, int batchSize, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var p = new DynamicParameters(); p.Add("Now", now); p.Add("B", Math.Max(100, batchSize));
        string Over(string col) => string.Join("", retention.Select((kv, i) => { p.Add($"S{i}", kv.Key); p.Add($"C{i}", now.AddDays(-kv.Value)); return $" OR (source_type = @S{i} AND {col} <= @C{i})"; }));
        async Task<int> Loop(string sql)
        {
            int total = 0, n;
            do { n = await db.ExecuteAsync(new CommandDefinition(sql, p, commandTimeout: 120, cancellationToken: ct)); total += n; } while (n >= Math.Max(100, batchSize) && !ct.IsCancellationRequested);
            return total;
        }
        var companies = await Loop($"DELETE TOP (@B) FROM dbo.ls_intel_companies WHERE expires_at <= @Now{Over("identity_verified_at")};");
        var contacts = await Loop($"DELETE TOP (@B) FROM dbo.ls_intel_contacts WHERE expires_at <= @Now{Over("verified_at")};");
        var signals = await Loop("DELETE TOP (@B) FROM dbo.ls_intel_signals WHERE valid_until <= @Now;");
        p.Add("AuditCut", now.AddDays(-Math.Max(1, auditRetentionDays)));
        var audit = await Loop("DELETE TOP (@B) FROM dbo.ls_intel_audit WHERE at <= @AuditCut;");
        return new PurgeResult(companies, contacts, signals, 0, audit);
    }

    public async Task<bool> IsSuppressedAsync(Guid orgId, string domain, string? contactName, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        return await db.ExecuteScalarAsync<int>(new CommandDefinition(@"
            SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.ls_intel_suppressions WHERE domain = @Domain AND (org_id IS NULL OR org_id = @Org) AND (contact_key = '' OR contact_key = @Key)) THEN 1 ELSE 0 END;",
            new { Domain = IntelNormalizer.Domain(domain), Org = orgId, Key = string.IsNullOrWhiteSpace(contactName) ? null : IntelNormalizer.ContactHash(contactName) }, cancellationToken: ct)) == 1;
    }

    public async Task EnqueueDeletionAsync(IntelDeletionRequest r, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            IF NOT EXISTS (SELECT 1 FROM dbo.ls_intel_deletion_requests WHERE id = @Id)
                INSERT dbo.ls_intel_deletion_requests (id, kind, org_id, domain, contact_name, suppress, reason, requested_at, status) VALUES (@Id, @Kind, @OrgId, @Domain, @ContactName, @Suppress, @Reason, @RequestedAt, 'pending');",
            new { r.Id, r.Kind, r.OrgId, Domain = r.Domain is null ? null : IntelNormalizer.Domain(r.Domain), r.ContactName, r.Suppress, r.Reason, r.RequestedAt }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<IntelDeletionRequest>> ClaimDeletionsAsync(int max, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<(Guid id, string kind, Guid? org_id, string? domain, string? contact_name, bool suppress, string reason, DateTimeOffset requested_at)>(new CommandDefinition(@"
            ;WITH c AS (SELECT TOP (@Max) * FROM dbo.ls_intel_deletion_requests WITH (UPDLOCK, READPAST, ROWLOCK)
                        WHERE status = 'pending' OR (status = 'processing' AND claimed_at < DATEADD(minute, -15, @Now)) ORDER BY requested_at)
            UPDATE c SET status = 'processing', claimed_at = @Now
            OUTPUT inserted.id, inserted.kind, inserted.org_id, inserted.domain, inserted.contact_name, inserted.suppress, inserted.reason, inserted.requested_at;",
            new { Max = max, Now = now }, cancellationToken: ct));
        return rows.Select(r => new IntelDeletionRequest { Id = r.id, Kind = r.kind, OrgId = r.org_id, Domain = r.domain, ContactName = r.contact_name, Suppress = r.suppress, Reason = r.reason, RequestedAt = r.requested_at, Status = "processing" }).ToList();
    }

    public async Task<IntelAudit> ApplyDeletionAsync(IntelDeletionRequest r, int cacheRows, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        var domain = r.Domain is null ? null : IntelNormalizer.Domain(r.Domain);
        var existing = await db.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT status FROM dbo.ls_intel_deletion_requests WITH (UPDLOCK, HOLDLOCK) WHERE id = @Id", new { r.Id }, tx, cancellationToken: ct));
        if (existing == "done") return new IntelAudit { At = now, Action = "deletion_repeat", RequestId = r.Id, OrgId = r.OrgId, Kind = r.Kind, Domain = domain };

        var p = new { Org = r.OrgId, Domain = domain, Name = r.ContactName?.Trim() };
        int companies = 0, contacts = 0, signals = 0;
        // "Mine" = the owner's copy only when OrgId is given; with no owner a company/contact request reaches every scope.
        const string Scope = "(@Org IS NULL OR (scope = 'org' AND org_key = @Org))";           // companies, contacts (indexed on org_key)
        const string SignalScope = "(@Org IS NULL OR (scope = 'org' AND org_id = @Org))";
        if (r.Kind == "organization")
        {
            if (r.OrgId is null) throw new ArgumentException("An organization deletion needs an organization.");
            companies = await db.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_intel_companies WHERE scope = 'org' AND org_key = @Org;", p, tx, cancellationToken: ct));
            contacts = await db.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_intel_contacts WHERE scope = 'org' AND org_key = @Org;", p, tx, cancellationToken: ct));
            signals = await db.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_intel_signals WHERE scope = 'org' AND org_id = @Org;", p, tx, cancellationToken: ct));
            await db.ExecuteAsync(new CommandDefinition("DELETE dbo.ls_intel_suppressions WHERE org_id = @Org;", p, tx, cancellationToken: ct));
        }
        else if (r.Kind == "company")
        {
            companies = await db.ExecuteAsync(new CommandDefinition($"DELETE dbo.ls_intel_companies WHERE domain = @Domain AND {Scope};", p, tx, cancellationToken: ct));
            contacts = await db.ExecuteAsync(new CommandDefinition($"DELETE dbo.ls_intel_contacts WHERE domain = @Domain AND {Scope};", p, tx, cancellationToken: ct));
            signals = await db.ExecuteAsync(new CommandDefinition($"DELETE dbo.ls_intel_signals WHERE domain = @Domain AND {SignalScope};", p, tx, cancellationToken: ct));
        }
        else if (r.Kind == "contact")
            contacts = await db.ExecuteAsync(new CommandDefinition($"DELETE dbo.ls_intel_contacts WHERE domain = @Domain AND full_name = @Name AND {Scope};", p, tx, cancellationToken: ct));
        else throw new ArgumentException($"Unknown deletion kind '{r.Kind}'.");

        if (r.Suppress && r.Kind != "organization")
            await db.ExecuteAsync(new CommandDefinition(@"
                MERGE dbo.ls_intel_suppressions WITH (UPDLOCK, HOLDLOCK) AS t
                USING (SELECT ISNULL(@Org, " + ZeroOrg + @") AS org_key, @Domain AS domain, @Key AS contact_key) s ON t.org_key = s.org_key AND t.domain = s.domain AND t.contact_key = s.contact_key
                WHEN NOT MATCHED THEN INSERT (org_id, domain, contact_key, reason, request_id, created_at) VALUES (@Org, @Domain, @Key, @Reason, @Id, @Now);",
                new { Org = r.OrgId, Domain = domain, Key = r.Kind == "contact" ? IntelNormalizer.ContactHash(r.ContactName) : "", r.Reason, r.Id, Now = now }, tx, cancellationToken: ct));

        var audit = new IntelAudit { At = now, Action = "deletion", RequestId = r.Id, OrgId = r.OrgId, Kind = r.Kind, Domain = domain,
            ContactHash = r.Kind == "contact" ? IntelNormalizer.ContactHash(r.ContactName) : null, Companies = companies, Contacts = contacts, Signals = signals, CacheRows = cacheRows, Details = r.Reason };
        audit.Id = await db.ExecuteScalarAsync<long>(new CommandDefinition(@"
            INSERT dbo.ls_intel_audit (at, action, request_id, org_id, kind, domain, contact_hash, companies, contacts, signals, cache_rows, details)
            OUTPUT inserted.id VALUES (@At, @Action, @RequestId, @OrgId, @Kind, @Domain, @ContactHash, @Companies, @Contacts, @Signals, @CacheRows, @Details);", audit, tx, cancellationToken: ct));
        // The request is recorded as done and the person's name is cleared from it: the audit keeps only a hash.
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_deletion_requests AS t USING (SELECT @Id AS id) s ON t.id = s.id
            WHEN MATCHED THEN UPDATE SET status = 'done', completed_at = @Now, contact_name = NULL
            WHEN NOT MATCHED THEN INSERT (id, kind, org_id, domain, contact_name, suppress, reason, requested_at, status, completed_at) VALUES (@Id, @Kind, @OrgId, @Domain, NULL, @Suppress, @Reason, @RequestedAt, 'done', @Now);",
            new { r.Id, r.Kind, r.OrgId, Domain = domain, r.Suppress, r.Reason, r.RequestedAt, Now = now }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return audit;
    }

    public async Task WriteAuditAsync(IntelAudit a, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            INSERT dbo.ls_intel_audit (at, action, request_id, org_id, kind, domain, contact_hash, companies, contacts, signals, cache_rows, details)
            VALUES (@At, @Action, @RequestId, @OrgId, @Kind, @Domain, @ContactHash, @Companies, @Contacts, @Signals, @CacheRows, @Details);", a, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<IntelAudit>> GetAuditAsync(DateTimeOffset since, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<IntelAudit>(new CommandDefinition(@"
            SELECT id AS Id, at AS At, action AS Action, request_id AS RequestId, org_id AS OrgId, kind AS Kind, domain AS Domain, contact_hash AS ContactHash,
                   companies AS Companies, contacts AS Contacts, signals AS Signals, cache_rows AS CacheRows, details AS Details
            FROM dbo.ls_intel_audit WHERE at >= @Since ORDER BY id;", new { Since = since }, cancellationToken: ct));
        return rows.ToList();
    }

    // Dapper row shapes (snake_case columns)
    private sealed class IntelCompanyRow
    {
        public Guid id { get; set; } public string scope { get; set; } = ""; public Guid? org_id { get; set; } public string domain { get; set; } = ""; public string name { get; set; } = "";
        public string? industry { get; set; } public string? location { get; set; } public string? size_hint { get; set; } public string? description { get; set; }
        public string source_type { get; set; } = ""; public string? source_url { get; set; } public DateTimeOffset first_seen_at { get; set; }
        public DateTimeOffset identity_verified_at { get; set; } public DateTimeOffset attributes_verified_at { get; set; } public DateTimeOffset expires_at { get; set; } public string status { get; set; } = "active"; public string? channels_json { get; set; }
        public IntelCompany ToModel() => new() { Id = id, Scope = scope == "org" ? IntelScope.Org : IntelScope.Global, OrgId = org_id, Domain = domain, Name = name, Industry = industry, Location = location, SizeHint = size_hint, Description = description,
            SourceType = source_type, SourceUrl = source_url, FirstSeenAt = first_seen_at, IdentityVerifiedAt = identity_verified_at, AttributesVerifiedAt = attributes_verified_at, ExpiresAt = expires_at, Status = status,
            Channels = string.IsNullOrWhiteSpace(channels_json) ? [] : System.Text.Json.JsonSerializer.Deserialize<List<IntelChannel>>(channels_json) ?? [] };
    }

    private sealed class IntelContactRow
    {
        public Guid id { get; set; } public string scope { get; set; } = ""; public Guid? org_id { get; set; } public string domain { get; set; } = ""; public string full_name { get; set; } = "";
        public string? title { get; set; } public string? department { get; set; } public string? seniority { get; set; } public string? location { get; set; }
        public string evidence_quote { get; set; } = ""; public string evidence_url { get; set; } = ""; public string source_type { get; set; } = "";
        public DateTimeOffset first_seen_at { get; set; } public DateTimeOffset verified_at { get; set; } public DateTimeOffset expires_at { get; set; } public string? channels_json { get; set; }
        public IntelContact ToModel() => new() { Id = id, Scope = scope == "org" ? IntelScope.Org : IntelScope.Global, OrgId = org_id, Domain = domain, FullName = full_name, Title = title, Department = department, Seniority = seniority, Location = location,
            EvidenceQuote = evidence_quote, EvidenceUrl = evidence_url, SourceType = source_type, FirstSeenAt = first_seen_at, VerifiedAt = verified_at, ExpiresAt = expires_at,
            Channels = string.IsNullOrWhiteSpace(channels_json) ? [] : System.Text.Json.JsonSerializer.Deserialize<List<IntelChannel>>(channels_json) ?? [] };
    }

    private sealed class IntelSignalRow
    {
        public string scope { get; set; } = ""; public Guid? org_id { get; set; } public string domain { get; set; } = ""; public string summary { get; set; } = "";
        public string evidence_url { get; set; } = ""; public DateTimeOffset observed_at { get; set; } public DateTimeOffset valid_until { get; set; }
    }
}
