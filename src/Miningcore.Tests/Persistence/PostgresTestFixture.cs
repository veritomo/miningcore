using System.Diagnostics.CodeAnalysis;
using Npgsql;
using Xunit;

namespace Miningcore.Tests.Persistence;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresTestFixture.ConnectionStringEnvVar)))
            Skip = $"Set {PostgresTestFixture.ConnectionStringEnvVar} to run PostgreSQL 19 integration tests.";
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgresTestSuiteDefinition : ICollectionFixture<PostgresTestFixture>
{
    public const string Name = "Postgres19";
}

public sealed class PostgresTestFixture : IAsyncDisposable
{
    public const string ConnectionStringEnvVar = "MININGCORE_TEST_POSTGRES_CS";

    private NpgsqlDataSource? dataSource;

    public string? ConnectionString { get; } =
        Environment.GetEnvironmentVariable(ConnectionStringEnvVar);

    public NpgsqlDataSource DataSource
    {
        get
        {
            if(string.IsNullOrWhiteSpace(ConnectionString))
                throw new InvalidOperationException($"{ConnectionStringEnvVar} is not configured.");

            return dataSource ??= NpgsqlDataSource.Create(ConnectionString);
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Executes bundled static schema scripts from test output.")]
    public async Task ResetSchemaAsync(CancellationToken ct = default)
    {
        var scriptsDir = Path.Combine(AppContext.BaseDirectory, "Scripts");
        var cleanSql = await File.ReadAllTextAsync(Path.Combine(scriptsDir, "cleandb.sql"), ct);
        var createSql = await File.ReadAllTextAsync(Path.Combine(scriptsDir, "createdb.sql"), ct);

        await using var con = await DataSource.OpenConnectionAsync(ct);

        await using(var cleanCmd = new NpgsqlCommand(cleanSql, con))
            await cleanCmd.ExecuteNonQueryAsync(ct);

        await using(var createCmd = new NpgsqlCommand(createSql, con))
            await createCmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if(dataSource != null)
            await dataSource.DisposeAsync();
    }
}
