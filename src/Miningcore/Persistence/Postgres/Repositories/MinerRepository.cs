using Miningcore.Persistence.Model;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class MinerRepository
{
    public async Task<MinerSettings?> GetSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string address, CancellationToken ct = default)
    {
        const string query = @"SELECT address, paymentthreshold, created, updated FROM miner_settings
            WHERE address = @address";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("address", address);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct))
            return null;

        return new MinerSettings
        {
            Address = reader.GetString(0),
            PaymentThreshold = reader.GetInt64(1),
            Created = reader.GetDateTime(2),
            Updated = reader.GetDateTime(3)
        };
    }

    public async Task UpdateSettingsAsync(NpgsqlConnection con, NpgsqlTransaction? tx, MinerSettings settings, CancellationToken ct = default)
    {
        const string query = @"INSERT INTO miner_settings(address, paymentthreshold, created, updated)
            VALUES(@address, @paymentThreshold, now(), now())
            ON CONFLICT (address) DO UPDATE
            SET paymentthreshold = @paymentThreshold, updated = now()";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("address", settings.Address);
        cmd.Parameters.Add(new NpgsqlParameter("paymentThreshold", NpgsqlDbType.Bigint) { Value = settings.PaymentThreshold });

        await cmd.ExecuteNonQueryAsync(ct);
    }
}
