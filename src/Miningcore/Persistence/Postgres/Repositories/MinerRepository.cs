using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class MinerRepository
{
    public async Task<MinerSettings?> GetSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string poolId, string address)
    {
        const string query = @"SELECT poolid, address, paymentthreshold, created, updated FROM miner_settings
            WHERE poolid = @poolId AND address = @address";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("address", address);

        await using var reader = await cmd.ExecuteReaderAsync();
        if(!await reader.ReadAsync())
            return null;

        return new MinerSettings
        {
            PoolId = reader.GetString(0),
            Address = reader.GetString(1),
            PaymentThreshold = reader.GetDecimal(2),
            Created = reader.GetDateTime(3),
            Updated = reader.GetDateTime(4)
        };
    }

    public async Task UpdateSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, MinerSettings settings)
    {
        const string query = @"INSERT INTO miner_settings(poolid, address, paymentthreshold, created, updated)
            VALUES(@poolId, @address, @paymentThreshold, now(), now())
            ON CONFLICT ON CONSTRAINT miner_settings_pkey DO UPDATE
            SET paymentthreshold = @paymentThreshold, updated = now()
            WHERE miner_settings.poolid = @poolId AND miner_settings.address = @address";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", settings.PoolId);
        cmd.Parameters.AddWithValue("address", settings.Address);
        cmd.Parameters.Add(new NpgsqlParameter("paymentThreshold", NpgsqlDbType.Numeric) { Value = settings.PaymentThreshold });

        await cmd.ExecuteNonQueryAsync();
    }
}
