using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;

namespace LeadSphere.Discovery.Function.Repositories;

public interface IDiscoveryJobRepository
{
    Task<bool> ExistsAsync(Guid orgId, Guid jobId, Guid searchId, CancellationToken cancellationToken);
    Task UpdateStatusAsync(Guid orgId, Guid jobId, string status, string? errorMessage, DateTimeOffset? startedAt, DateTimeOffset? completedAt, CancellationToken cancellationToken);
    Task UpdateCountersAsync(Guid orgId, Guid jobId, int companiesFound, int contactsFound, CancellationToken cancellationToken);

    /// <summary>Companies analyzed so far by this logical search (durable across Service Bus redeliveries). 0 when unknown.</summary>
    Task<int> GetCompaniesAnalyzedAsync(Guid orgId, Guid jobId, CancellationToken cancellationToken) => Task.FromResult(0);

    Task SetCompaniesAnalyzedAsync(Guid orgId, Guid jobId, int analyzed, CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Progress stage of the search (discovering_companies, finding_decision_makers, ...). Skipped on older schemas.</summary>
    Task SetStageAsync(Guid orgId, Guid jobId, string stage, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class DiscoveryJobRepository : IDiscoveryJobRepository
{
    private readonly ISqlConnectionFactory _connectionFactory;

    public DiscoveryJobRepository(ISqlConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task<bool> ExistsAsync(Guid orgId, Guid jobId, Guid searchId, CancellationToken cancellationToken)
    {
        const string sql = @"
            SELECT COUNT(1)
            FROM ls_discovery_jobs
            WHERE org_id = @OrgId AND id = @JobId AND search_id = @SearchId;";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new { OrgId = orgId, JobId = jobId, SearchId = searchId }, cancellationToken: cancellationToken);
        var count = await connection.ExecuteScalarAsync<int>(command);
        return count > 0;
    }

    public async Task UpdateStatusAsync(Guid orgId, Guid jobId, string status, string? errorMessage, DateTimeOffset? startedAt, DateTimeOffset? completedAt, CancellationToken cancellationToken)
    {
        const string sql = @"
            UPDATE ls_discovery_jobs
            SET
                status = @Status,
                error_message = @ErrorMessage,
                started_at = COALESCE(@StartedAt, started_at),
                completed_at = COALESCE(@CompletedAt, completed_at),
                updated_at = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            WHERE org_id = @OrgId AND id = @JobId
              AND (status <> N'cancelled' OR @Status = N'cancelled');";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new
        {
            OrgId = orgId,
            JobId = jobId,
            Status = status,
            ErrorMessage = errorMessage,
            StartedAt = startedAt,
            CompletedAt = completedAt
        }, cancellationToken: cancellationToken);

        await connection.ExecuteAsync(command);
    }

    // ls_discovery_jobs.companies_analyzed is added by Leadsphere-Api (additive startup schema). Older schema: the counter is skipped.
    private const string AnalyzedGuard = "IF COL_LENGTH(N'dbo.ls_discovery_jobs', N'companies_analyzed') IS NOT NULL ";

    public async Task<int> GetCompaniesAnalyzedAsync(Guid orgId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        return await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            AnalyzedGuard + "EXEC sp_executesql N'SELECT ISNULL(companies_analyzed, 0) FROM ls_discovery_jobs WHERE org_id = @o AND id = @j', N'@o UNIQUEIDENTIFIER, @j UNIQUEIDENTIFIER', @o = @OrgId, @j = @JobId",
            new { OrgId = orgId, JobId = jobId }, cancellationToken: cancellationToken)) ?? 0;
    }

    public async Task SetCompaniesAnalyzedAsync(Guid orgId, Guid jobId, int analyzed, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        // Monotonic: a slower duplicate delivery can never lower the counter.
        await connection.ExecuteAsync(new CommandDefinition(
            AnalyzedGuard + "EXEC sp_executesql N'UPDATE ls_discovery_jobs SET companies_analyzed = @a WHERE org_id = @o AND id = @j AND ISNULL(companies_analyzed, 0) < @a', N'@o UNIQUEIDENTIFIER, @j UNIQUEIDENTIFIER, @a INT', @o = @OrgId, @j = @JobId, @a = @A",
            new { OrgId = orgId, JobId = jobId, A = analyzed }, cancellationToken: cancellationToken));
    }

    public async Task UpdateCountersAsync(Guid orgId, Guid jobId, int companiesFound, int contactsFound, CancellationToken cancellationToken)
    {
        const string sql = @"
            UPDATE ls_discovery_jobs
            SET
                companies_found_count = @CompaniesFound,
                contacts_found_count = @ContactsFound,
                updated_at = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            WHERE org_id = @OrgId AND id = @JobId;";

        await using var connection = _connectionFactory.CreateConnection();
        var command = new CommandDefinition(sql, new
        {
            OrgId = orgId,
            JobId = jobId,
            CompaniesFound = companiesFound,
            ContactsFound = contactsFound
        }, cancellationToken: cancellationToken);

        await connection.ExecuteAsync(command);
    }

    // ls_discovery_jobs.stage is added by Leadsphere-Api (additive startup schema). Older schema: the stage is simply not recorded.
    public async Task SetStageAsync(Guid orgId, Guid jobId, string stage, CancellationToken cancellationToken)
    {
        await using var connection = _connectionFactory.CreateConnection();
        await connection.ExecuteAsync(new CommandDefinition(
            "IF COL_LENGTH(N'dbo.ls_discovery_jobs', N'stage') IS NOT NULL EXEC sp_executesql N'UPDATE ls_discovery_jobs SET stage = @s WHERE org_id = @o AND id = @j AND status NOT IN (N''cancelled'', N''failed'')', N'@o UNIQUEIDENTIFIER, @j UNIQUEIDENTIFIER, @s NVARCHAR(40)', @o = @OrgId, @j = @JobId, @s = @Stage",
            new { OrgId = orgId, JobId = jobId, Stage = stage }, cancellationToken: cancellationToken));
    }
}
