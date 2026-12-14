using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public class ShareRepository
{
    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    public async Task BatchInsertAsync(NpgsqlConnection con, NpgsqlTransaction? tx, IEnumerable<Share> shares, CancellationToken ct)
    {
        const string query = @"COPY shares (poolid, blockheight, difficulty,
            networkdifficulty, miner, worker, useragent, ipaddress, source, created) FROM STDIN (FORMAT BINARY)";

        await using var writer = await con.BeginBinaryImportAsync(query, ct);
        foreach(var share in shares)
        {
            await writer.StartRowAsync(ct);

            await writer.WriteAsync(share.PoolId, ct);
            await writer.WriteAsync((long) share.BlockHeight, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(share.Difficulty, NpgsqlDbType.Double, ct);
            await writer.WriteAsync(share.NetworkDifficulty, NpgsqlDbType.Double, ct);
            await writer.WriteAsync(share.Miner, ct);
            await writer.WriteAsync(share.Worker, ct);
            await writer.WriteAsync(share.UserAgent, ct);
            await writer.WriteAsync(share.IpAddress, ct);
            await writer.WriteAsync(share.Source, ct);
            await writer.WriteAsync(AsUtc(share.Created), NpgsqlDbType.TimestampTz, ct);
        }

        await writer.CompleteAsync(ct);
    }

    public async Task<Share[]> ReadSharesBeforeAsync(NpgsqlConnection con, string poolId, DateTime before,
        bool inclusive, int pageSize, CancellationToken ct)
    {
        var query = $@"SELECT poolid, blockheight, difficulty, networkdifficulty, miner, worker, useragent, ipaddress, source, created
            FROM shares WHERE poolid = @poolId AND created {(inclusive ? "<=" : "<")} @before
            ORDER BY created DESC FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<Share>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new Share
            {
                PoolId = reader.GetString(0),
                BlockHeight = (ulong) reader.GetInt64(1),
                Difficulty = reader.GetDouble(2),
                NetworkDifficulty = reader.GetDouble(3),
                Miner = reader.GetString(4),
                Worker = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                UserAgent = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                IpAddress = reader.GetString(7),
                Source = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                Created = reader.GetDateTime(9)
            });
        }

        return list.ToArray();
    }

    public async Task<long> CountSharesBeforeAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, DateTime before, CancellationToken ct)
    {
        const string query = "SELECT count(*) FROM shares WHERE poolid = @poolId AND created < @before";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result);
    }

    public async Task<long> CountSharesByMinerAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, string miner, CancellationToken ct)
    {
        const string query = "SELECT count(*) FROM shares WHERE poolid = @poolId AND miner = @miner";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("miner", miner);

        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result);
    }

    public async Task<double?> GetEffortBetweenCreatedAsync(NpgsqlConnection con, string poolId, double shareConst, DateTime start, DateTime end)
    {
        const string query = "SELECT SUM((difficulty * @shareConst) / networkdifficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created < @end";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("shareConst", NpgsqlDbType.Double) { Value = shareConst });
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? null : Convert.ToDouble(result);
    }

    public async Task DeleteSharesByMinerAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, string miner, CancellationToken ct)
    {
        const string query = "DELETE FROM shares WHERE poolid = @poolId AND miner = @miner";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("miner", miner);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteSharesBeforeAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, DateTime before, CancellationToken ct)
    {
        const string query = "DELETE FROM shares WHERE poolid = @poolId AND created < @before";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<double?> GetAccumulatedShareDifficultyBetweenAsync(NpgsqlConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM(difficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created < @end";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToDouble(result);
    }

    public async Task<double?> GetEffectiveAccumulatedShareDifficultyBetweenAsync(NpgsqlConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM(difficulty / networkdifficulty) FROM shares WHERE poolid = @poolId AND created > @start AND created < @end";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToDouble(result);
    }

    public async Task<MinerWorkerHashes[]> GetHashAccumulationBetweenAsync(NpgsqlConnection con, string poolId, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = @"SELECT SUM(difficulty), COUNT(difficulty), MIN(created) AS firstshare, MAX(created) AS lastshare, miner, worker FROM shares
            WHERE poolid = @poolId AND created >= @start AND created <= @end
            GROUP BY miner, worker";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var list = new List<MinerWorkerHashes>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new MinerWorkerHashes
            {
                Sum = reader.GetDouble(0),
                Count = reader.GetInt64(1),
                FirstShare = reader.GetDateTime(2),
                LastShare = reader.GetDateTime(3),
                Miner = reader.GetString(4),
                Worker = reader.IsDBNull(5) ? string.Empty : reader.GetString(5)
            });
        }

        return list.ToArray();
    }

    public async Task<KeyValuePair<string, double>[]> GetAccumulatedUserAgentShareDifficultyBetweenAsync(
        NpgsqlConnection con, string poolId, DateTime start, DateTime end, bool byVersion, CancellationToken ct)
    {
        const string query = @"SELECT SUM(difficulty) AS value, REGEXP_REPLACE(useragent, '/.+', '') AS key FROM shares
                WHERE poolid = @poolId AND created > @start AND created < @end
                GROUP BY key ORDER BY value DESC";

        const string queryByVersion = @"SELECT SUM(difficulty) AS value, useragent AS key FROM shares
            WHERE poolid = @poolId AND created > @start AND created < @end
            GROUP BY key ORDER BY value DESC";

        await using var cmd = new NpgsqlCommand(!byVersion ? query : queryByVersion, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var list = new List<KeyValuePair<string, double>>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(KeyValuePair.Create(
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.GetDouble(0)));
        }

        return list.ToArray();
    }

    public async Task<string[]> GetRecentyUsedIpAddressesAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string poolId, string miner, CancellationToken ct)
    {
        const string query = @"SELECT DISTINCT s.ipaddress FROM (SELECT ipaddress FROM shares
            WHERE poolid = @poolId AND miner = @miner ORDER BY created DESC LIMIT 100) s";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("miner", miner);

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            list.Add(reader.GetString(0));

        return list.ToArray();
    }
}
