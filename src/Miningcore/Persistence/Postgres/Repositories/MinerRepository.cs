using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class MinerRepository
{
    public async Task<MinerSettings?> GetSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string address)
    {
        const string query = @"SELECT address, paymentthreshold, created, updated FROM miner_settings
            WHERE address = @address";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("address", address);

        await using var reader = await cmd.ExecuteReaderAsync();
        if(!await reader.ReadAsync())
            return null;

        return new MinerSettings
        {
            Address = reader.GetString(0),
            PaymentThreshold = reader.GetDecimal(1),
            Created = reader.GetDateTime(2),
            Updated = reader.GetDateTime(3)
        };
    }

    public async Task UpdateSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, MinerSettings settings)
    {
        const string query = @"INSERT INTO miner_settings(address, paymentthreshold, created, updated)
            VALUES(@address, @paymentThreshold, now(), now())
            ON CONFLICT (address) DO UPDATE
            SET paymentthreshold = @paymentThreshold, updated = now()";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("address", settings.Address);
        cmd.Parameters.Add(new NpgsqlParameter("paymentThreshold", NpgsqlDbType.Numeric) { Value = settings.PaymentThreshold });

        await cmd.ExecuteNonQueryAsync();
    }
}
