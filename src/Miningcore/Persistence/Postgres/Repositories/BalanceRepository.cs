using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class BalanceRepository
{
    public async Task<int> AddAmountAsync(NpgsqlConnection con, NpgsqlTransaction tx,
        string poolId, string address, decimal amount, string usage, params string[] tags)
    {
        var now = DateTime.UtcNow;

        const string changeQuery = @"INSERT INTO balance_changes(poolid, address, amount, usage, tags, created)
            VALUES(@poolId, @address, @amount, @usage, @tags, @created)";

        await using(var changeCmd = new NpgsqlCommand(changeQuery, con, tx))
        {
            changeCmd.Parameters.AddWithValue("poolId", poolId);
            changeCmd.Parameters.AddWithValue("address", address);
            changeCmd.Parameters.Add(new NpgsqlParameter("amount", NpgsqlDbType.Numeric) { Value = amount });
            changeCmd.Parameters.AddWithValue("usage", (object?) usage ?? DBNull.Value);
            changeCmd.Parameters.Add(new NpgsqlParameter("tags", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = (object?) tags ?? DBNull.Value });
            changeCmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = now });

            await changeCmd.ExecuteNonQueryAsync();
        }

        const string balanceQuery = @"INSERT INTO balances(poolid, address, amount, created, updated)
            VALUES(@poolId, @address, @amount, @now, @now)
            ON CONFLICT (poolid, address) DO UPDATE
            SET amount = balances.amount + EXCLUDED.amount, updated = EXCLUDED.updated";

        await using var balanceCmd = new NpgsqlCommand(balanceQuery, con, tx);
        balanceCmd.Parameters.AddWithValue("poolId", poolId);
        balanceCmd.Parameters.AddWithValue("address", address);
        balanceCmd.Parameters.Add(new NpgsqlParameter("amount", NpgsqlDbType.Numeric) { Value = amount });
        balanceCmd.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });

        return await balanceCmd.ExecuteNonQueryAsync();
    }

    public async Task<decimal> GetBalanceAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string poolId, string address)
    {
        const string query = @"SELECT amount FROM balances WHERE poolid = @poolId AND address = @address";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("address", address);

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? 0m : Convert.ToDecimal(result);
    }

    public Task<decimal> GetBalanceAsync(NpgsqlConnection con, string poolId, string address)
    {
        return GetBalanceAsync(con, null, poolId, address);
    }

    public async Task<Balance[]> GetPoolBalancesOverThresholdAsync(NpgsqlConnection con, string poolId, decimal minimum)
    {
        const string query = @"SELECT b.poolid, b.address, b.amount, b.created, b.updated
            FROM balances b
            LEFT JOIN miner_settings ms ON ms.poolid = b.poolid AND ms.address = b.address
            WHERE b.poolid = @poolId AND b.amount >= COALESCE(ms.paymentthreshold, @minimum)";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("minimum", NpgsqlDbType.Numeric) { Value = minimum });

        var list = new List<Balance>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while(await reader.ReadAsync())
        {
            list.Add(new Balance
            {
                PoolId = reader.GetString(0),
                Address = reader.GetString(1),
                Amount = reader.GetDecimal(2),
                Created = reader.GetDateTime(3),
                Updated = reader.GetDateTime(4)
            });
        }

        return list.ToArray();
    }

    public async Task<int> GetBalanceChangeCountByTagAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, string tag)
    {
        const string query = @"SELECT COUNT(*) FROM balance_changes WHERE poolid = @poolId AND @tag <@ tags";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("tag", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new[] { tag } });

        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt32(result);
    }

    public async Task<BalanceChange[]> GetBalanceChangesByTagAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, string tag)
    {
        const string query = @"SELECT id, poolid, address, amount, usage, created FROM balance_changes WHERE poolid = @poolId
            AND @tag <@ tags
            ORDER BY created DESC";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("tag", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = new[] { tag } });

        var list = new List<BalanceChange>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while(await reader.ReadAsync())
        {
            list.Add(new BalanceChange
            {
                Id = reader.GetInt64(0),
                PoolId = reader.GetString(1),
                Address = reader.GetString(2),
                Amount = reader.GetDecimal(3),
                Usage = reader.IsDBNull(4) ? null : reader.GetString(4),
                Created = reader.GetDateTime(5)
            });
        }

        return list.ToArray();
    }
}
