using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Npgsql;
using NpgsqlTypes;
using MinerStats = Miningcore.Persistence.Model.Projections.MinerStats;

namespace Miningcore.Persistence.Postgres.Repositories;

public class StatsRepository
{
    public StatsRepository(TimeProvider clock)
    {
        this.clock = clock;
    }

    private readonly TimeProvider clock;
    private static readonly TimeSpan MinerStatsMaxAge = TimeSpan.FromMinutes(20);

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    public async Task InsertPoolStatsAsync(NpgsqlConnection con, NpgsqlTransaction tx, PoolStats stats, CancellationToken ct)
    {
        const string query = @"INSERT INTO poolstats(poolid, connectedminers, poolhashrate, networkhashrate,
            networkdifficulty, lastnetworkblocktime, blockheight, connectedpeers, sharespersecond, created)
            VALUES(@poolId, @connectedMiners, @poolHashrate, @networkHashrate, @networkDifficulty,
            @lastNetworkBlockTime, @blockHeight, @connectedPeers, @sharesPerSecond, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", stats.PoolId);
        cmd.Parameters.AddWithValue("connectedMiners", stats.ConnectedMiners);
        cmd.Parameters.Add(new NpgsqlParameter("poolHashrate", NpgsqlDbType.Double) { Value = (double) stats.PoolHashrate });
        cmd.Parameters.Add(new NpgsqlParameter("networkHashrate", NpgsqlDbType.Double) { Value = stats.NetworkHashrate });
        cmd.Parameters.Add(new NpgsqlParameter("networkDifficulty", NpgsqlDbType.Double) { Value = stats.NetworkDifficulty });
        cmd.Parameters.Add(new NpgsqlParameter("lastNetworkBlockTime", NpgsqlDbType.TimestampTz)
        {
            Value = stats.LastNetworkBlockTime.HasValue ? AsUtc(stats.LastNetworkBlockTime.Value) : DBNull.Value
        });
        cmd.Parameters.Add(new NpgsqlParameter("blockHeight", NpgsqlDbType.Bigint) { Value = stats.BlockHeight });
        cmd.Parameters.AddWithValue("connectedPeers", stats.ConnectedPeers);
        cmd.Parameters.Add(new NpgsqlParameter("sharesPerSecond", NpgsqlDbType.Double) { Value = (double) stats.SharesPerSecond });
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(stats.Created) });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task InsertMinerWorkerPerformanceStatsAsync(NpgsqlConnection con, NpgsqlTransaction tx, MinerWorkerPerformanceStats stats, CancellationToken ct)
    {
        const string query = @"INSERT INTO minerstats(poolid, miner, worker, hashrate, sharespersecond, created)
            VALUES(@poolId, @miner, @worker, @hashrate, @sharesPerSecond, @created)";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("poolId", stats.PoolId);
        cmd.Parameters.AddWithValue("miner", stats.Miner);
        cmd.Parameters.AddWithValue("worker", stats.Worker ?? string.Empty);
        cmd.Parameters.Add(new NpgsqlParameter("hashrate", NpgsqlDbType.Double) { Value = stats.Hashrate });
        cmd.Parameters.Add(new NpgsqlParameter("sharesPerSecond", NpgsqlDbType.Double) { Value = stats.SharesPerSecond });
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(stats.Created) });

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<PoolStats?> GetLastPoolStatsAsync(NpgsqlConnection con, string poolId, CancellationToken ct)
    {
        const string query = @"SELECT id, poolid, connectedminers, poolhashrate, networkhashrate,
            networkdifficulty, lastnetworkblocktime, blockheight, connectedpeers, sharespersecond, created
            FROM poolstats WHERE poolid = @poolId ORDER BY created DESC FETCH NEXT 1 ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct))
            return null;

        return new PoolStats
        {
            Id = reader.GetInt64(0),
            PoolId = reader.GetString(1),
            ConnectedMiners = reader.GetInt32(2),
            PoolHashrate = (float) reader.GetDouble(3),
            NetworkHashrate = reader.GetDouble(4),
            NetworkDifficulty = reader.GetDouble(5),
            LastNetworkBlockTime = reader.IsDBNull(6) ? null : reader.GetDateTime(6),
            BlockHeight = reader.GetInt64(7),
            ConnectedPeers = reader.GetInt32(8),
            SharesPerSecond = (int) reader.GetDouble(9),
            Created = reader.GetDateTime(10)
        };
    }

    public async Task<decimal> GetTotalPoolPaymentsAsync(NpgsqlConnection con, string poolId, CancellationToken ct)
    {
        const string query = "SELECT sum(amount) FROM payments WHERE poolid = @poolId";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0m : Convert.ToDecimal(result);
    }

    public async Task<PoolStats[]> GetPoolPerformanceBetweenAsync(NpgsqlConnection con, string poolId,
        SampleInterval interval, DateTime start, DateTime end, CancellationToken ct)
    {
        var trunc = interval switch
        {
            SampleInterval.Hour => "hour",
            SampleInterval.Day => "day",
            _ => throw new ArgumentOutOfRangeException(nameof(interval))
        };

        var query = @$"SELECT date_trunc('{trunc}', created) AS created,
            AVG(poolhashrate) AS poolhashrate, AVG(networkhashrate) AS networkhashrate, AVG(networkdifficulty) AS networkdifficulty,
            CAST(AVG(connectedminers) AS BIGINT) AS connectedminers
            FROM poolstats
            WHERE poolid = @poolId AND created >= @start AND created <= @end
            GROUP BY date_trunc('{trunc}', created)
            ORDER BY created;";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var list = new List<PoolStats>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new PoolStats
            {
                Created = reader.GetDateTime(0),
                PoolHashrate = reader.IsDBNull(1) ? 0f : (float) reader.GetDouble(1),
                NetworkHashrate = reader.IsDBNull(2) ? 0d : reader.GetDouble(2),
                NetworkDifficulty = reader.IsDBNull(3) ? 0d : reader.GetDouble(3),
                ConnectedMiners = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetInt64(4))
            });
        }

        return list.ToArray();
    }

    public async Task<MinerStats?> GetMinerStatsAsync(NpgsqlConnection con, NpgsqlTransaction tx, string poolId, string miner, CancellationToken ct)
    {
        const string summaryQuery = @"SELECT (SELECT SUM(difficulty) FROM shares WHERE poolid = @poolId AND miner = @miner) AS pendingshares,
            (SELECT amount FROM balances WHERE poolid = @poolId AND address = @miner) AS pendingbalance,
            (SELECT SUM(amount) FROM payments WHERE poolid = @poolId AND address = @miner) AS totalpaid,
            (SELECT SUM(amount) FROM payments WHERE poolid = @poolId AND address = @miner AND created >= date_trunc('day', now())) AS todaypaid";

        const string lastPaymentQuery = @"SELECT id, poolid, coin, address, amount, transactionconfirmationdata, created FROM payments
            WHERE poolid = @poolId AND address = @miner
            ORDER BY created DESC LIMIT 1";

        const string lastUpdateQuery = @"SELECT created FROM minerstats WHERE poolid = @poolId AND miner = @miner
            ORDER BY created DESC LIMIT 1";

        await using var batch = new NpgsqlBatch(con, tx);

        var summaryCmd = new NpgsqlBatchCommand(summaryQuery);
        summaryCmd.Parameters.AddWithValue("poolId", poolId);
        summaryCmd.Parameters.AddWithValue("miner", miner);
        batch.BatchCommands.Add(summaryCmd);

        var lastPaymentCmd = new NpgsqlBatchCommand(lastPaymentQuery);
        lastPaymentCmd.Parameters.AddWithValue("poolId", poolId);
        lastPaymentCmd.Parameters.AddWithValue("miner", miner);
        batch.BatchCommands.Add(lastPaymentCmd);

        var lastUpdateCmd = new NpgsqlBatchCommand(lastUpdateQuery);
        lastUpdateCmd.Parameters.AddWithValue("poolId", poolId);
        lastUpdateCmd.Parameters.AddWithValue("miner", miner);
        batch.BatchCommands.Add(lastUpdateCmd);

        MinerStats? result = null;
        DateTime? lastUpdate = null;

        await using(var reader = await batch.ExecuteReaderAsync(ct))
        {
            if(await reader.ReadAsync(ct))
            {
                result = new MinerStats
                {
                    PendingShares = reader.IsDBNull(0) ? 0d : reader.GetDouble(0),
                    PendingBalance = reader.IsDBNull(1) ? 0m : reader.GetDecimal(1),
                    TotalPaid = reader.IsDBNull(2) ? 0m : reader.GetDecimal(2),
                    TodayPaid = reader.IsDBNull(3) ? 0m : reader.GetDecimal(3)
                };
            }

            if(result == null)
                return null;

            if(await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
                result.LastPayment = PaymentRepository.ReadPayment(reader);

            if(await reader.NextResultAsync(ct) && await reader.ReadAsync(ct) && !reader.IsDBNull(0))
                lastUpdate = reader.GetDateTime(0);
        }

        if(lastUpdate.HasValue && (clock.GetUtcNow().UtcDateTime - DateTime.SpecifyKind(lastUpdate.Value, DateTimeKind.Utc) > MinerStatsMaxAge))
            lastUpdate = null;

        if(lastUpdate.HasValue)
        {
            const string statsQuery = @"SELECT poolid, miner, worker, hashrate, sharespersecond, created
                FROM minerstats WHERE poolid = @poolId AND miner = @miner AND created = @created";

            var stats = new List<MinerWorkerPerformanceStats>();
            await using(var cmd = new NpgsqlCommand(statsQuery, con, tx))
            {
                cmd.Parameters.AddWithValue("poolId", poolId);
                cmd.Parameters.AddWithValue("miner", miner);
                cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = AsUtc(lastUpdate.Value) });

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while(await reader.ReadAsync(ct))
                {
                    stats.Add(new MinerWorkerPerformanceStats
                    {
                        PoolId = reader.GetString(0),
                        Miner = reader.GetString(1),
                        Worker = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                        Hashrate = reader.GetDouble(3),
                        SharesPerSecond = reader.GetDouble(4),
                        Created = reader.GetDateTime(5)
                    });
                }
            }

            if(stats.Count > 0)
            {
                result.Performance = new WorkerPerformanceStatsContainer
                {
                    Workers = stats.ToDictionary(x => x.Worker ?? string.Empty, x => new WorkerPerformanceStats
                    {
                        Hashrate = x.Hashrate,
                        SharesPerSecond = x.SharesPerSecond
                    }),
                    Created = stats[0].Created
                };
            }
        }

        return result;
    }

    public async Task<MinerWorkerHashrate[]> GetPoolMinerWorkerHashratesAsync(NpgsqlConnection con, string poolId, CancellationToken ct)
    {
        const string query =
            @"SELECT s.miner, s.worker, s.hashrate FROM
            (
                WITH cte AS
                (
                    SELECT
                        ROW_NUMBER() OVER (partition BY miner, worker ORDER BY created DESC) as rk,
                        miner, worker, hashrate
                    FROM minerstats
                    WHERE poolid = @poolId
                )
                SELECT miner, worker, hashrate
                FROM cte
                WHERE rk = 1
            ) s
            WHERE s.hashrate > 0;";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);

        var list = new List<MinerWorkerHashrate>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new MinerWorkerHashrate
            {
                Miner = reader.GetString(0),
                Worker = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                Hashrate = reader.GetDouble(2)
            });
        }

        return list.ToArray();
    }

    public async Task<WorkerPerformanceStatsContainer[]> GetMinerPerformanceBetweenThreeMinutelyAsync(NpgsqlConnection con, string poolId, string miner,
        DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = @"SELECT date_trunc('hour', created) AS created,
            (extract(minute FROM created)::int / 3) AS partition,
            worker, AVG(hashrate) AS hashrate, AVG(sharespersecond) AS sharespersecond
            FROM minerstats
            WHERE poolid = @poolId AND miner = @miner AND created >= @start AND created <= @end
            GROUP BY 1, 2, worker
            ORDER BY 1, 2, worker";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("miner", miner);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var list = new List<MinerWorkerPerformanceStats>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            var created = reader.GetDateTime(0).AddMinutes(3 * reader.GetInt32(1));
            list.Add(new MinerWorkerPerformanceStats
            {
                Created = created,
                Worker = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                Hashrate = reader.GetDouble(3),
                SharesPerSecond = reader.GetDouble(4)
            });
        }

        return list
            .GroupBy(x => x.Created)
            .Select(x => new WorkerPerformanceStatsContainer
            {
                Created = x.Key,
                Workers = x.ToDictionary(y => y.Worker, y => new WorkerPerformanceStats
                {
                    Hashrate = y.Hashrate,
                    SharesPerSecond = y.SharesPerSecond
                })
            })
            .ToArray();
    }

    public Task<WorkerPerformanceStatsContainer[]> GetMinerPerformanceBetweenMinutelyAsync(NpgsqlConnection con, string poolId, string miner,
        DateTime start, DateTime end, CancellationToken ct) =>
        GetMinerPerformanceTruncatedAsync(con, "minute", poolId, miner, start, end, ct);

    public Task<WorkerPerformanceStatsContainer[]> GetMinerPerformanceBetweenHourlyAsync(NpgsqlConnection con, string poolId, string miner,
        DateTime start, DateTime end, CancellationToken ct) =>
        GetMinerPerformanceTruncatedAsync(con, "hour", poolId, miner, start, end, ct);

    public Task<WorkerPerformanceStatsContainer[]> GetMinerPerformanceBetweenDailyAsync(NpgsqlConnection con, string poolId, string miner,
        DateTime start, DateTime end, CancellationToken ct) =>
        GetMinerPerformanceTruncatedAsync(con, "day", poolId, miner, start, end, ct);

    private static async Task<WorkerPerformanceStatsContainer[]> GetMinerPerformanceTruncatedAsync(
        NpgsqlConnection con, string trunc, string poolId, string miner, DateTime start, DateTime end, CancellationToken ct)
    {
        var query = @$"SELECT worker, date_trunc('{trunc}', created) AS created, AVG(hashrate) AS hashrate,
            AVG(sharespersecond) AS sharespersecond FROM minerstats
            WHERE poolid = @poolId AND miner = @miner AND created >= @start AND created <= @end
            GROUP BY date_trunc('{trunc}', created), worker
            ORDER BY created, worker;";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.AddWithValue("miner", miner);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var list = new List<MinerWorkerPerformanceStats>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new MinerWorkerPerformanceStats
            {
                Worker = reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                Created = reader.GetDateTime(1),
                Hashrate = reader.GetDouble(2),
                SharesPerSecond = reader.GetDouble(3)
            });
        }

        return list
            .GroupBy(x => x.Created)
            .Select(x => new WorkerPerformanceStatsContainer
            {
                Created = x.Key,
                Workers = x.ToDictionary(y => y.Worker ?? string.Empty, y => new WorkerPerformanceStats
                {
                    Hashrate = y.Hashrate,
                    SharesPerSecond = y.SharesPerSecond
                })
            })
            .ToArray();
    }

    public async Task<MinerWorkerPerformanceStats[]> PagePoolMinersByHashrateAsync(NpgsqlConnection con, string poolId,
        DateTime from, int page, int pageSize, CancellationToken ct)
    {
        const string query =
            @"WITH tmp AS
            (
                SELECT
                    ms.miner,
                    ms.hashrate,
                    ms.sharespersecond,
                    ROW_NUMBER() OVER(PARTITION BY ms.miner ORDER BY ms.hashrate DESC) AS rk
                FROM (SELECT miner, SUM(hashrate) AS hashrate, SUM(sharespersecond) AS sharespersecond
                   FROM minerstats
                   WHERE poolid = @poolId AND created >= @from GROUP BY miner, created) ms
            )
            SELECT t.miner, t.hashrate, t.sharespersecond
            FROM tmp t
            WHERE t.rk = 1
            ORDER BY t.hashrate DESC
            OFFSET @offset FETCH NEXT @pageSize ROWS ONLY";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.AddWithValue("poolId", poolId);
        cmd.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = AsUtc(from) });
        cmd.Parameters.AddWithValue("offset", page * pageSize);
        cmd.Parameters.AddWithValue("pageSize", pageSize);

        var list = new List<MinerWorkerPerformanceStats>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            list.Add(new MinerWorkerPerformanceStats
            {
                Miner = reader.GetString(0),
                Hashrate = reader.GetDouble(1),
                SharesPerSecond = reader.GetDouble(2)
            });
        }

        return list.ToArray();
    }

    public async Task<int> DeletePoolStatsBeforeAsync(NpgsqlConnection con, DateTime date, CancellationToken ct)
    {
        const string query = @"DELETE FROM poolstats WHERE created < @date";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("date", NpgsqlDbType.TimestampTz) { Value = AsUtc(date) });

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteMinerStatsBeforeAsync(NpgsqlConnection con, DateTime date, CancellationToken ct)
    {
        const string query = @"DELETE FROM minerstats WHERE created < @date";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("date", NpgsqlDbType.TimestampTz) { Value = AsUtc(date) });

        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
