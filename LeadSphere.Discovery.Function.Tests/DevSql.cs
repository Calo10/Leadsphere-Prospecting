using Dapper;
using LeadSphere.Discovery.Function.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;

namespace LeadSphere.Discovery.Function.Tests;

/// <summary>Runs only when LS_DEV_SQL points at LeadsphereDB-dev. It refuses any other database, so it can never touch production.</summary>
public sealed class DevSqlFactAttribute : FactAttribute
{
    public DevSqlFactAttribute() { if (!DevDb.Available) Skip = "LS_DEV_SQL is not set (real SQL validation runs only against LeadsphereDB-dev)."; }
}

public static class DevDb
{
    public const string RequiredDatabase = "LeadsphereDB-dev";
    private static readonly string? Cs = Environment.GetEnvironmentVariable("LS_DEV_SQL");
    public static bool Available => !string.IsNullOrWhiteSpace(Cs);
    public static ISqlConnectionFactory Factory { get; } = new DevFactory();
    public static string Connection => Cs ?? throw new InvalidOperationException("LS_DEV_SQL");

    /// <summary>Marker suffix of every domain the tests create; cleanup removes exactly these rows.</summary>
    public const string Suffix = ".itest.invalid";

    public static SqlConnection Open()
    {
        Guard();
        var c = new SqlConnection(Connection);
        c.Open();
        return c;
    }

    public static async Task CleanAsync()
    {
        using var c = Open();
        foreach (var t in new[] { "ls_intel_companies", "ls_intel_contacts", "ls_intel_signals", "ls_intel_suppressions" })
            if (await c.ExecuteScalarAsync<int?>($"SELECT OBJECT_ID('dbo.{t}')") is not null)
                await c.ExecuteAsync($"WHILE 1 = 1 BEGIN DELETE TOP (4000) dbo.{t} WHERE domain LIKE '%{Suffix}'; IF @@ROWCOUNT = 0 BREAK; END", commandTimeout: 600);
        if (await c.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.ls_intel_deletion_requests')") is not null) await c.ExecuteAsync($"DELETE dbo.ls_intel_deletion_requests WHERE domain LIKE '%{Suffix}' OR reason LIKE 'itest%'");
        if (await c.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.ls_intel_audit')") is not null) await c.ExecuteAsync($"DELETE dbo.ls_intel_audit WHERE domain LIKE '%{Suffix}' OR details LIKE 'itest%'");
        if (await c.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('dbo.ls_research_cache')") is not null) await c.ExecuteAsync("DELETE dbo.ls_research_cache WHERE cache_key LIKE 'itest%' OR payload LIKE '%itest.invalid%'");
        await c.ExecuteAsync($"DELETE dbo.ls_companies WHERE domain LIKE '%{Suffix}'");
    }

    private sealed class DevFactory : ISqlConnectionFactory { public SqlConnection CreateConnection() { Guard(); return new(Connection); } }
    internal static void Guard() { if (!string.Equals(new SqlConnectionStringBuilder(Connection).InitialCatalog, RequiredDatabase, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Refusing to run: the connection is not " + RequiredDatabase); }
}
