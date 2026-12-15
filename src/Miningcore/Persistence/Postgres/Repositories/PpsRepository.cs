using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public sealed class PpsRepository
{
    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    public async Task<DateTime?> GetLastSettledCreatedAsync(
        NpgsqlConnection con, NpgsqlTransaction? tx, CancellationToken ct = default)
    {
        var query = tx != null
            ? "SELECT last_settled_created FROM pps_state WHERE id = 1 FOR UPDATE"
            : "SELECT last_settled_created FROM pps_state WHERE id = 1";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        var result = await cmd.ExecuteScalarAsync(ct);

        return result is null or DBNull ? null : (DateTime) result;
    }

    public async Task UpsertLastSettledCreatedAsync(
        NpgsqlConnection con, NpgsqlTransaction tx, DateTime lastSettledCreatedUtc, DateTime nowUtc, CancellationToken ct = default)
    {
        const string query = @"INSERT INTO pps_state (id, last_settled_created, updated)
            VALUES (1, @lastSettled, @now)
            ON CONFLICT (id) DO UPDATE SET
                last_settled_created = GREATEST(pps_state.last_settled_created, EXCLUDED.last_settled_created),
                updated = EXCLUDED.updated";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("lastSettled", NpgsqlDbType.TimestampTz) { Value = AsUtc(lastSettledCreatedUtc) });
        cmd.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = AsUtc(nowUtc) });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Dictionary<string, decimal>> GetFractionalAccrualsAsync(
        NpgsqlConnection con, NpgsqlTransaction tx, string[] addresses, CancellationToken ct = default)
    {
        var result = new Dictionary<string, decimal>(addresses.Length, StringComparer.Ordinal);
        if(addresses.Length == 0)
            return result;

        const string query = @"SELECT address, fractional_sats
            FROM pps_accruals
            WHERE address = ANY(@addresses)
            FOR UPDATE";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = addresses });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetDecimal(1);

        return result;
    }

    public async Task UpsertFractionalAccrualsAsync(
        NpgsqlConnection con, NpgsqlTransaction tx, IReadOnlyDictionary<string, decimal> remainders, DateTime nowUtc, CancellationToken ct = default)
    {
        if(remainders.Count == 0)
            return;

        var count = remainders.Count;
        var addresses = new string[count];
        var fractional = new decimal[count];
        var updatedUtc = AsUtc(nowUtc);

        var i = 0;
        foreach(var kvp in remainders)
        {
            addresses[i] = kvp.Key;
            fractional[i] = decimal.Round(kvp.Value, 12, MidpointRounding.ToZero);
            i++;
        }

        const string query = @"INSERT INTO pps_accruals (address, fractional_sats, updated)
            SELECT address, fractional_sats, @updated
            FROM UNNEST(@addresses, @fractional) AS t(address, fractional_sats)
            ON CONFLICT (address) DO UPDATE SET
                fractional_sats = EXCLUDED.fractional_sats,
                updated = EXCLUDED.updated";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = addresses });
        cmd.Parameters.Add(new NpgsqlParameter("fractional", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = fractional });
        cmd.Parameters.Add(new NpgsqlParameter("updated", NpgsqlDbType.TimestampTz) { Value = updatedUtc });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordReserveEntryAsync(
        NpgsqlConnection con, NpgsqlTransaction tx, string entryType, long amountSats, ulong? blockHeight,
        string? note, DateTime createdUtc, CancellationToken ct = default)
    {
        const string query = @"INSERT INTO pool_reserves (entry_type, amount_sats, block_height, note, created)
            VALUES (@entryType, @amountSats, @blockHeight, @note, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("entryType", entryType);
        cmd.Parameters.Add(new NpgsqlParameter("amountSats", NpgsqlDbType.Bigint) { Value = amountSats });
        cmd.Parameters.Add(new NpgsqlParameter("blockHeight", NpgsqlDbType.Bigint)
        {
            Value = blockHeight.HasValue ? (long) blockHeight.Value : DBNull.Value
        });
        cmd.Parameters.AddWithValue("note", (object?) note ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(createdUtc) });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> GetReserveBalanceAsync(NpgsqlConnection con, CancellationToken ct = default)
    {
        const string query = "SELECT COALESCE(SUM(amount_sats), 0) FROM pool_reserves";

        await using var cmd = new NpgsqlCommand(query, con);
        var result = await cmd.ExecuteScalarAsync(ct);

        return result is null or DBNull ? 0L : Convert.ToInt64(result);
    }
}
