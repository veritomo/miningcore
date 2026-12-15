using System.Data;
using Npgsql;

namespace Miningcore.Extensions;

public static class NpgsqlDataSourceExtensions
{
    public static async Task Run(this NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, Task> action, CancellationToken ct = default)
    {
        await using var con = await dataSource.OpenConnectionAsync(ct);
        await action(con);
    }

    public static async Task<T> Run<T>(this NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, Task<T>> action, CancellationToken ct = default)
    {
        await using var con = await dataSource.OpenConnectionAsync(ct);
        return await action(con);
    }

    public static async Task RunTx(this NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, NpgsqlTransaction, Task> action,
        bool autoCommit = true, IsolationLevel isolation = IsolationLevel.ReadCommitted, CancellationToken ct = default)
    {
        await using var con = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await con.BeginTransactionAsync(isolation, ct);

        try
        {
            await action(con, tx);

            if(autoCommit)
                await tx.CommitAsync(ct);
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Preserve original exception
            }

            throw;
        }
    }

    public static async Task<T> RunTx<T>(this NpgsqlDataSource dataSource,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> func,
        bool autoCommit = true, IsolationLevel isolation = IsolationLevel.ReadCommitted, CancellationToken ct = default)
    {
        await using var con = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await con.BeginTransactionAsync(isolation, ct);

        try
        {
            var result = await func(con, tx);

            if(autoCommit)
                await tx.CommitAsync(ct);

            return result;
        }
        catch
        {
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
            catch
            {
                // Preserve original exception
            }

            throw;
        }
    }
}
