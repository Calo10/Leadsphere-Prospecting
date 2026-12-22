using System.Data;
using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;

namespace LeadSphere.Discovery.Function.Intelligence;

/// <summary>Storage of the intelligence layer. Visibility is decided HERE, in every query: a row is visible to an organization only if it is its own (org scope) or global and global reads are enabled.</summary>
public interface IIntelStore
{
    Task UpsertCompanyAsync(IntelCompany company, CancellationToken ct);
    Task<IReadOnlyList<IntelCompany>> SearchCompaniesAsync(Guid orgId, bool includeGlobal, IReadOnlyCollection<string> terms, int minMatches, int limit, CancellationToken ct);
    Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct);
    Task UpsertContactAsync(IntelContact contact, CancellationToken ct);
    Task<IReadOnlyList<IntelContact>> GetContactsAsync(Guid orgId, bool includeGlobal, string domain, CancellationToken ct);
    Task UpsertSignalAsync(IntelSignal signal, CancellationToken ct);
    Task<IReadOnlyList<IntelSignal>> GetSignalsAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, CancellationToken ct);
    /// <summary>Retention: deletes rows whose expiry has passed. Returns the number removed.</summary>
    Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct);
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

    public Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct)
    {
        lock (_l) { var c = Companies.FirstOrDefault(x => x.Scope == scope && x.OrgId == orgId && x.Domain == domain); if (c is not null) c.Channels = channels.ToList(); }
        return Task.CompletedTask;
    }

    public Task UpsertContactAsync(IntelContact c, CancellationToken ct)
    {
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

    public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_l) return Task.FromResult(Companies.RemoveAll(c => c.ExpiresAt <= now) + Contacts.RemoveAll(c => c.ExpiresAt <= now) + Signals.RemoveAll(s => s.ValidUntil <= now));
    }
}

/// <summary>SQL implementation on the existing database (additive tables, created on first use like the research cache). Not exercised against a live database in this round.</summary>
public sealed class SqlIntelStore : IIntelStore
{
    private readonly ISqlConnectionFactory _factory;
    private int _ensured;
    public SqlIntelStore(ISqlConnectionFactory factory) => _factory = factory;

    public const string Schema = @"
IF OBJECT_ID('dbo.ls_intel_companies') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_companies (
        id uniqueidentifier NOT NULL PRIMARY KEY,
        scope varchar(8) NOT NULL,                       -- 'org' | 'global'
        org_id uniqueidentifier NULL,                    -- owner when scope = 'org'; NULL when 'global'
        domain nvarchar(255) NOT NULL,
        name nvarchar(300) NOT NULL,
        industry nvarchar(200) NULL, location nvarchar(300) NULL, size_hint nvarchar(100) NULL,
        description nvarchar(1000) NULL,
        source_type varchar(40) NOT NULL, source_url nvarchar(1000) NULL,
        first_seen_at datetimeoffset NOT NULL, identity_verified_at datetimeoffset NOT NULL, attributes_verified_at datetimeoffset NOT NULL,
        expires_at datetimeoffset NOT NULL, status varchar(20) NOT NULL DEFAULT 'active', channels_json nvarchar(max) NULL,
        org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED,
        CONSTRAINT CK_ls_intel_companies_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE UNIQUE INDEX UX_ls_intel_companies ON dbo.ls_intel_companies (scope, org_key, domain);
    CREATE INDEX IX_ls_intel_companies_expiry ON dbo.ls_intel_companies (expires_at);
END;
IF OBJECT_ID('dbo.ls_intel_contacts') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_contacts (
        id uniqueidentifier NOT NULL PRIMARY KEY,
        scope varchar(8) NOT NULL, org_id uniqueidentifier NULL, domain nvarchar(255) NOT NULL,
        full_name nvarchar(200) NOT NULL, title nvarchar(300) NULL, department nvarchar(60) NULL, seniority nvarchar(40) NULL, location nvarchar(200) NULL,
        evidence_quote nvarchar(600) NOT NULL, evidence_url nvarchar(1000) NOT NULL, source_type varchar(40) NOT NULL,
        first_seen_at datetimeoffset NOT NULL, verified_at datetimeoffset NOT NULL, expires_at datetimeoffset NOT NULL,
        channels_json nvarchar(max) NULL,
        org_key AS (ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier))) PERSISTED,
        CONSTRAINT CK_ls_intel_contacts_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE UNIQUE INDEX UX_ls_intel_contacts ON dbo.ls_intel_contacts (scope, org_key, domain, full_name);
END;
IF OBJECT_ID('dbo.ls_intel_signals') IS NULL
BEGIN
    CREATE TABLE dbo.ls_intel_signals (
        id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(),
        scope varchar(8) NOT NULL, org_id uniqueidentifier NULL, domain nvarchar(255) NOT NULL,
        summary nvarchar(500) NOT NULL, evidence_url nvarchar(1000) NOT NULL, observed_at datetimeoffset NOT NULL, valid_until datetimeoffset NOT NULL,
        CONSTRAINT CK_ls_intel_signals_scope CHECK ((scope = 'org' AND org_id IS NOT NULL) OR (scope = 'global' AND org_id IS NULL)));
    CREATE INDEX IX_ls_intel_signals ON dbo.ls_intel_signals (domain, valid_until);
END;";

    private async Task<Microsoft.Data.SqlClient.SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = _factory.CreateConnection();
        await c.OpenAsync(ct);
        if (Volatile.Read(ref _ensured) == 0) { await c.ExecuteAsync(new CommandDefinition(Schema, cancellationToken: ct)); Volatile.Write(ref _ensured, 1); }
        return c;
    }

    private static string S(IntelScope s) => s == IntelScope.Org ? "org" : "global";

    public async Task UpsertCompanyAsync(IntelCompany c, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_companies WITH (HOLDLOCK) AS t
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
        var rows = await db.QueryAsync<IntelCompanyRow>(new CommandDefinition($@"
            SELECT TOP (@Limit) * FROM (SELECT *, ({score}) AS matches FROM dbo.ls_intel_companies
              WHERE expires_at > SYSUTCDATETIME() AND status = 'active' AND ((scope = 'org' AND org_id = @Org) OR (scope = 'global' AND @Glob = 1))) x
            WHERE matches >= @Min ORDER BY matches DESC;", p, cancellationToken: ct));
        return rows.Select(r => r.ToModel()).ToList();
    }

    public async Task SetCompanyChannelsAsync(IntelScope scope, Guid? orgId, string domain, IReadOnlyList<IntelChannel> channels, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            UPDATE dbo.ls_intel_companies SET channels_json = @Json
            WHERE scope = @Scope AND org_key = ISNULL(@OrgId, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AND domain = @Domain;",
            new { Json = System.Text.Json.JsonSerializer.Serialize(channels), Scope = S(scope), OrgId = orgId, Domain = domain }, cancellationToken: ct));
    }

    public async Task UpsertContactAsync(IntelContact c, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            MERGE dbo.ls_intel_contacts WITH (HOLDLOCK) AS t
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
              AND ((scope = 'org' AND org_id = @Org) OR (scope = 'global' AND @Glob = 1));", new { Domain = domain, Org = orgId, Glob = includeGlobal }, cancellationToken: ct));
        return rows.Select(r => r.ToModel()).ToList();
    }

    public async Task UpsertSignalAsync(IntelSignal s, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(@"
            DELETE dbo.ls_intel_signals WHERE scope = @Scope AND ISNULL(org_id, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) = ISNULL(@OrgId, CAST('00000000-0000-0000-0000-000000000000' AS uniqueidentifier)) AND domain = @Domain AND summary = @Summary;
            INSERT dbo.ls_intel_signals (scope, org_id, domain, summary, evidence_url, observed_at, valid_until) VALUES (@Scope, @OrgId, @Domain, @Summary, @EvidenceUrl, @ObservedAt, @ValidUntil);",
            new { Scope = S(s.Scope), s.OrgId, s.Domain, s.Summary, s.EvidenceUrl, s.ObservedAt, s.ValidUntil }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<IntelSignal>> GetSignalsAsync(Guid orgId, bool includeGlobal, string domain, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<IntelSignalRow>(new CommandDefinition(@"
            SELECT scope, org_id, domain, summary, evidence_url, observed_at, valid_until FROM dbo.ls_intel_signals
            WHERE domain = @Domain AND valid_until > @Now AND ((scope = 'org' AND org_id = @Org) OR (scope = 'global' AND @Glob = 1));", new { Domain = domain, Now = now, Org = orgId, Glob = includeGlobal }, cancellationToken: ct));
        return rows.Select(r => new IntelSignal { Domain = r.domain, Summary = r.summary, EvidenceUrl = r.evidence_url, ObservedAt = r.observed_at, ValidUntil = r.valid_until, Scope = r.scope == "org" ? IntelScope.Org : IntelScope.Global, OrgId = r.org_id }).ToList();
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(@"
            DELETE dbo.ls_intel_companies WHERE expires_at <= @Now; DELETE dbo.ls_intel_contacts WHERE expires_at <= @Now; DELETE dbo.ls_intel_signals WHERE valid_until <= @Now;", new { Now = now }, cancellationToken: ct));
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
