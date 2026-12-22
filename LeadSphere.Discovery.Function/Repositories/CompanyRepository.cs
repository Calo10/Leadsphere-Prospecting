using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;

namespace LeadSphere.Discovery.Function.Repositories;

/// <summary>A stored company still waiting for contact discovery, with what the scoring rubric needs.</summary>
public sealed record PendingContactCompany(Guid Id, string Name, string Domain, double? FitScore, string? AiSummary, string? BuySignal);

public interface ICompanyRepository
{
    Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken cancellationToken);
    Task<Guid> InsertAsync(
        Guid orgId,
        Guid searchId,
        AiCompanyData company,
        AiExtractionResult extraction,
        CompanyEnrichmentData enrichment,
        CancellationToken cancellationToken);

    /// <summary>
    /// Inserts only while the organization's stored-prospect capacity allows it (count + insert are atomic under the same SQL application
    /// lock Leadsphere-Api uses for manual creation). Returns null when the capacity is full. <paramref name="capacityLimit"/> null = no limit.
    /// </summary>
    async Task<Guid?> InsertWithinCapacityAsync(Guid orgId, Guid searchId, AiCompanyData company, AiExtractionResult extraction,
        CompanyEnrichmentData enrichment, long? capacityLimit, CancellationToken cancellationToken) =>
        await InsertAsync(orgId, searchId, company, extraction, enrichment, cancellationToken);

    /// <summary>Stored prospects (companies) of the organization.</summary>
    Task<long> CountAsync(Guid orgId, CancellationToken cancellationToken) => Task.FromResult(0L);

    /// <summary>Domains the organization already holds (delivered before): never returned again as new discoveries.</summary>
    Task<IReadOnlyCollection<string>> GetDomainsAsync(Guid orgId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<string>>([]);

    /// <summary>Companies already stored for this search (earlier deliveries of a sliced search included).</summary>
    Task<int> CountBySearchAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken) => Task.FromResult(0);

    /// <summary>Companies of this search whose contact discovery has not finished yet (no marker): resumable after a redelivery or a time budget.</summary>
    Task<IReadOnlyList<PendingContactCompany>> GetPendingContactCompaniesAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PendingContactCompany>>([]);

    /// <summary>Records the outcome of contact discovery in the company metadata (status, count, time, company-level channels).</summary>
    Task MarkContactDiscoveryAsync(Guid orgId, Guid companyId, string discoveryJson, string? channelsJson, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class CompanyRepository : ICompanyRepository
{
    private readonly ISqlConnectionFactory _connectionFactory;

    public CompanyRepository(ISqlConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<bool> ExistsByDomainAsync(Guid orgId, string domain, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT COUNT(1)
            FROM ls_companies
            WHERE org_id = @OrgId AND domain = @Domain;";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new { OrgId = orgId, Domain = domain }, cancellationToken: cancellationToken);
        var count = await connection.ExecuteScalarAsync<int>(command);
        return count > 0;
    }

    public async Task<long> CountAsync(Guid orgId, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT_BIG(1) FROM ls_companies WHERE org_id = @OrgId", new { OrgId = orgId }, cancellationToken: cancellationToken));
    }

    /// <summary>Same resource name as Leadsphere-Api's SqlCapacityLock, so API creates and discovery inserts serialize together.</summary>
    internal static string CapacityResource(Guid orgId) => $"nexa-billing:{orgId:N}:prospects.stored.max".ToLowerInvariant();

    public async Task<Guid?> InsertWithinCapacityAsync(Guid orgId, Guid searchId, AiCompanyData company, AiExtractionResult extraction,
        CompanyEnrichmentData enrichment, long? capacityLimit, CancellationToken cancellationToken)
    {
        if (capacityLimit is null) return await InsertAsync(orgId, searchId, company, extraction, enrichment, cancellationToken);
        var row = PersistableCompanyMapper.Map(company, extraction, enrichment);
        const string sql = @"
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @lock INT;
            EXEC @lock = sp_getapplock @Resource = @Res, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
            IF @lock < 0 BEGIN ROLLBACK; THROW 51010, 'Prospect capacity lock timeout.', 1; END
            IF (SELECT COUNT_BIG(1) FROM ls_companies WHERE org_id = @OrgId) >= @Limit
            BEGIN
                ROLLBACK;
                SELECT CAST(NULL AS UNIQUEIDENTIFIER);
                RETURN;
            END
            DECLARE @ids TABLE (id UNIQUEIDENTIFIER);
            INSERT INTO ls_companies (
                org_id, search_id, name, domain, website, industry, employee_count, location, address, description,
                logo_url, linkedin_url, twitter_url, facebook_url, instagram_url, crunchbase_url,
                ticker, stock_price, stock_change_percent, stock_currency, stock_as_of,
                metadata_json)
            OUTPUT INSERTED.id INTO @ids
            VALUES (
                @OrgId, @SearchId, @Name, @Domain, @Website, @Industry, @EmployeeCount, @Location, @Address, @Description,
                @LogoUrl, @LinkedInUrl, @TwitterUrl, @FacebookUrl, @InstagramUrl, @CrunchbaseUrl,
                @Ticker, @StockPrice, @StockChangePercent, @StockCurrency, @StockAsOf,
                @MetadataJson);
            COMMIT;
            SELECT TOP 1 id FROM @ids;";
        await using var connection = _connectionFactory.CreateConnection();
        return await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(sql, new
        {
            OrgId = orgId, SearchId = searchId, Res = CapacityResource(orgId), Limit = capacityLimit.Value,
            row.Name, row.Domain, row.Website, row.Industry, row.EmployeeCount, row.Location, row.Address, row.Description,
            row.LogoUrl, row.LinkedInUrl, row.TwitterUrl, row.FacebookUrl, row.InstagramUrl, row.CrunchbaseUrl,
            row.Ticker, row.StockPrice, row.StockChangePercent, row.StockCurrency, row.StockAsOf, row.MetadataJson,
        }, cancellationToken: cancellationToken));
    }

    public async Task<Guid> InsertAsync(
        Guid orgId,
        Guid searchId,
        AiCompanyData company,
        AiExtractionResult extraction,
        CompanyEnrichmentData enrichment,
        CancellationToken cancellationToken)
    {
        var row = PersistableCompanyMapper.Map(company, extraction, enrichment);

        const string sql = @"
            INSERT INTO ls_companies (
                org_id, search_id, name, domain, website, industry, employee_count, location, address, description,
                logo_url, linkedin_url, twitter_url, facebook_url, instagram_url, crunchbase_url,
                ticker, stock_price, stock_change_percent, stock_currency, stock_as_of,
                metadata_json)
            OUTPUT INSERTED.id
            VALUES (
                @OrgId, @SearchId, @Name, @Domain, @Website, @Industry, @EmployeeCount, @Location, @Address, @Description,
                @LogoUrl, @LinkedInUrl, @TwitterUrl, @FacebookUrl, @InstagramUrl, @CrunchbaseUrl,
                @Ticker, @StockPrice, @StockChangePercent, @StockCurrency, @StockAsOf,
                @MetadataJson);";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new
        {
            OrgId = orgId,
            SearchId = searchId,
            row.Name,
            row.Domain,
            row.Website,
            row.Industry,
            row.EmployeeCount,
            row.Location,
            row.Address,
            row.Description,
            row.LogoUrl,
            row.LinkedInUrl,
            row.TwitterUrl,
            row.FacebookUrl,
            row.InstagramUrl,
            row.CrunchbaseUrl,
            row.Ticker,
            row.StockPrice,
            row.StockChangePercent,
            row.StockCurrency,
            row.StockAsOf,
            row.MetadataJson
        }, cancellationToken: cancellationToken);

        return await connection.ExecuteScalarAsync<Guid>(command);
    }

    public async Task<IReadOnlyCollection<string>> GetDomainsAsync(Guid orgId, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        var rows = await connection.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT LOWER(domain) FROM ls_companies WHERE org_id = @OrgId AND domain IS NOT NULL", new { OrgId = orgId }, cancellationToken: cancellationToken));
        return rows.ToList();
    }

    public async Task<int> CountBySearchAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(1) FROM ls_companies WHERE org_id = @OrgId AND search_id = @SearchId", new { OrgId = orgId, SearchId = searchId }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PendingContactCompany>> GetPendingContactCompaniesAsync(Guid orgId, Guid searchId, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT id AS Id, name AS Name, domain AS Domain,
                   TRY_CAST(JSON_VALUE(metadata_json, '$.fitScore') AS FLOAT) AS FitScore,
                   JSON_VALUE(metadata_json, '$.aiSummary') AS AiSummary,
                   JSON_VALUE(metadata_json, '$.buySignal') AS BuySignal
            FROM ls_companies
            WHERE org_id = @OrgId AND search_id = @SearchId AND domain IS NOT NULL
              AND JSON_VALUE(metadata_json, '$.contactDiscovery.status') IS NULL
            ORDER BY created_at;";
        await using var connection = _connectionFactory.CreateConnection();
        var rows = await connection.QueryAsync<PendingContactCompany>(new CommandDefinition(sql, new { OrgId = orgId, SearchId = searchId }, cancellationToken: cancellationToken));
        return rows.ToList();
    }

    public async Task MarkContactDiscoveryAsync(Guid orgId, Guid companyId, string discoveryJson, string? channelsJson, CancellationToken cancellationToken)
    {
        const string sql = @"
            UPDATE ls_companies
            SET metadata_json = JSON_MODIFY(JSON_MODIFY(ISNULL(metadata_json, N'{}'), '$.contactDiscovery', JSON_QUERY(@Discovery)),
                                            '$.channels', JSON_QUERY(@Channels)),
                updated_at = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            WHERE org_id = @OrgId AND id = @Id;";
        await using var connection = _connectionFactory.CreateConnection();
        await connection.ExecuteAsync(new CommandDefinition(sql, new { OrgId = orgId, Id = companyId, Discovery = discoveryJson, Channels = channelsJson }, cancellationToken: cancellationToken));
    }
}
