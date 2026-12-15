using Microsoft.Extensions.Diagnostics.HealthChecks;
using Miningcore.Blockchain.Bitcoin;
using Npgsql;

namespace Miningcore.Api;

public sealed class PostgresHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            await using var cmd = dataSource.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(timeoutCts.Token);

            return HealthCheckResult.Healthy();
        }
        catch(Exception ex)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL connectivity check failed", ex);
        }
    }
}

public sealed class PoolReadinessHealthCheck(BitcoinPool pool) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(pool.IsReady
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Pool has not received initial block template"));
    }
}
