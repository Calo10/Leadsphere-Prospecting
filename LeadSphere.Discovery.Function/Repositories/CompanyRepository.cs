using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;
using LeadSphere.Discovery.Function.Models;

namespace LeadSphere.Discovery.Function.Repositories;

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
}
