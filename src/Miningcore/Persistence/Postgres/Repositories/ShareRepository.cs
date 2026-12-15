using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Npgsql;
using NpgsqlTypes;

namespace Miningcore.Persistence.Postgres.Repositories;

public sealed class ShareRepository(TimeProvider? clock = null) : IDisposable
{
    private const string PartitionPrefix = "shares_";
    private const int MaxIdentityCacheEntries = 2_000_000;
    private static readonly TimeSpan WorkerLastSeenRefreshInterval = TimeSpan.FromMinutes(10);

    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, int> minerIdCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(int MinerId, string WorkerName), CachedWorker> workerCache = new();
    private readonly ConcurrentDictionary<DateOnly, byte> ensuredPartitions = new();
    private readonly SemaphoreSlim partitionLock = new(1, 1);

    private readonly record struct CachedWorker(
        int WorkerId,
        string? LastIp,
        string? LastUserAgent,
        DateTime LastSeenRefreshedUtc);

    public void Dispose()
    {
        partitionLock.Dispose();
    }

    public void InvalidateIdentityCache()
    {
        minerIdCache.Clear();
        workerCache.Clear();
    }

    private static DateTime AsUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    public static string GetPartitionName(DateOnly utcDate) =>
        string.Create(CultureInfo.InvariantCulture, $"{PartitionPrefix}{utcDate:yyyyMMdd}");

    public static bool TryParsePartitionDate(string tableName, out DateOnly utcDate)
    {
        if(!string.IsNullOrEmpty(tableName) &&
           tableName.Length == 15 &&
           tableName.StartsWith(PartitionPrefix, StringComparison.Ordinal))
        {
            return DateOnly.TryParseExact(
                tableName.AsSpan(PartitionPrefix.Length),
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out utcDate);
        }

        utcDate = default;
        return false;
    }

    public static bool IsPartitionEligibleForPruning(DateOnly partitionDate, DateTime cutoffUtc)
    {
        var nextDayUtc = partitionDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return nextDayUtc <= AsUtc(cutoffUtc);
    }

    public static string BuildCreatePartitionSql(DateOnly utcDate)
    {
        var partName = GetPartitionName(utcDate);
        var fromDate = utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var toDate = utcDate.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return $"CREATE TABLE IF NOT EXISTS {partName} PARTITION OF shares FOR VALUES FROM ('{fromDate} 00:00:00+00') TO ('{toDate} 00:00:00+00')";
    }

    public bool AreAllPartitionsEnsured(IEnumerable<DateOnly> utcDates)
    {
        foreach(var date in utcDates)
        {
            if(!ensuredPartitions.ContainsKey(date))
                return false;
        }

        return true;
    }

    public Task EnsurePartitionsForRangeAsync(
        NpgsqlConnection con, DateOnly startUtcDate, DateOnly endUtcDateInclusive, CancellationToken ct = default)
    {
        if(endUtcDateInclusive < startUtcDate)
            return Task.CompletedTask;

        var count = endUtcDateInclusive.DayNumber - startUtcDate.DayNumber + 1;
        var dates = new List<DateOnly>(count);
        for(var d = startUtcDate; d <= endUtcDateInclusive; d = d.AddDays(1))
            dates.Add(d);

        return EnsurePartitionsAsync(con, dates, ct);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Partition identifier and bounds are strictly formatted from DateOnly values.")]
    public async Task EnsurePartitionsAsync(NpgsqlConnection con, IEnumerable<DateOnly> utcDates, CancellationToken ct = default)
    {
        List<DateOnly>? missing = null;
        foreach(var date in utcDates)
        {
            if(!ensuredPartitions.ContainsKey(date))
            {
                missing ??= [];
                if(!missing.Contains(date))
                    missing.Add(date);
            }
        }

        if(missing is null)
            return;

        await partitionLock.WaitAsync(ct);
        try
        {
            foreach(var date in missing)
            {
                if(ensuredPartitions.ContainsKey(date))
                    continue;

                var sql = BuildCreatePartitionSql(date);
                await using var cmd = new NpgsqlCommand(sql, con);
                await cmd.ExecuteNonQueryAsync(ct);

                ensuredPartitions.TryAdd(date, 0);
            }
        }
        finally
        {
            partitionLock.Release();
        }
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Partition identifiers are reconstructed solely from parsed DateOnly values.")]
    public async Task<int> PrunePartitionsBeforeAsync(NpgsqlConnection con, DateTime cutoffUtc, CancellationToken ct = default)
    {
        const string listPartitionsQuery = @"SELECT c.relname
            FROM pg_inherits i
            JOIN pg_class p ON p.oid = i.inhparent
            JOIN pg_class c ON c.oid = i.inhrelid
            JOIN pg_namespace n ON n.oid = p.relnamespace
            WHERE p.relname = 'shares' AND n.nspname = current_schema()
            ORDER BY c.relname";

        var partitionsToDrop = new List<DateOnly>();
        await using(var listCmd = new NpgsqlCommand(listPartitionsQuery, con))
        await using(var reader = await listCmd.ExecuteReaderAsync(ct))
        {
            while(await reader.ReadAsync(ct))
            {
                var relname = reader.GetString(0);
                if(TryParsePartitionDate(relname, out var partDate) &&
                   IsPartitionEligibleForPruning(partDate, cutoffUtc))
                {
                    partitionsToDrop.Add(partDate);
                }
            }
        }

        if(partitionsToDrop.Count == 0)
            return 0;

        var dropped = 0;
        foreach(var partDate in partitionsToDrop)
        {
            var partName = GetPartitionName(partDate);

            // DETACH CONCURRENTLY must execute outside any transaction block
            await using(var detachCmd = new NpgsqlCommand($"ALTER TABLE shares DETACH PARTITION {partName} CONCURRENTLY", con))
                await detachCmd.ExecuteNonQueryAsync(ct);

            await using(var dropCmd = new NpgsqlCommand($"DROP TABLE IF EXISTS {partName}", con))
                await dropCmd.ExecuteNonQueryAsync(ct);

            ensuredPartitions.TryRemove(partDate, out _);
            dropped++;
        }

        return dropped;
    }

    public async Task BatchInsertAsync(NpgsqlConnection con, NpgsqlTransaction? tx, IReadOnlyList<Share> shares, CancellationToken ct)
    {
        if(shares.Count == 0)
            return;

        // 1. Resolve missing miner addresses in one batched round-trip
        Dictionary<string, int>? newlyResolvedMiners = null;
        List<string>? missingMiners = null;

        foreach(var share in shares)
        {
            if(!minerIdCache.ContainsKey(share.Miner))
            {
                missingMiners ??= [];
                if(!missingMiners.Contains(share.Miner))
                    missingMiners.Add(share.Miner);
            }
        }

        if(missingMiners is { Count: > 0 })
            newlyResolvedMiners = await UpsertMinersAsync(con, tx, [.. missingMiners], ct);

        // 2. Resolve missing workers or workers with stale/changed IP/UA metadata in one batched round-trip
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        Dictionary<(int MinerId, string WorkerName), PendingWorkerUpsert>? pendingWorkers = null;

        foreach(var share in shares)
        {
            var minerId = newlyResolvedMiners != null && newlyResolvedMiners.TryGetValue(share.Miner, out var newId)
                ? newId
                : minerIdCache[share.Miner];

            var workerName = share.Worker ?? string.Empty;
            var ip = string.IsNullOrEmpty(share.IpAddress) ? null : share.IpAddress;
            var ua = string.IsNullOrEmpty(share.UserAgent) ? null : share.UserAgent;
            var createdUtc = AsUtc(share.Created);

            var needsUpsert = !workerCache.TryGetValue((minerId, workerName), out var cached) ||
                (ip != null && !string.Equals(cached.LastIp, ip, StringComparison.Ordinal)) ||
                (ua != null && !string.Equals(cached.LastUserAgent, ua, StringComparison.Ordinal)) ||
                (nowUtc - cached.LastSeenRefreshedUtc >= WorkerLastSeenRefreshInterval);

            if(!needsUpsert)
                continue;

            pendingWorkers ??= [];
            var key = (minerId, workerName);

            if(pendingWorkers.TryGetValue(key, out var existing))
            {
                pendingWorkers[key] = new PendingWorkerUpsert(
                    minerId,
                    workerName,
                    ip ?? existing.Ip,
                    ua ?? existing.UserAgent,
                    createdUtc > existing.LastSeenUtc ? createdUtc : existing.LastSeenUtc);
            }
            else
            {
                pendingWorkers[key] = new PendingWorkerUpsert(minerId, workerName, ip, ua, createdUtc);
            }
        }

        Dictionary<(int MinerId, string WorkerName), CachedWorker>? newlyResolvedWorkers = null;
        if(pendingWorkers is { Count: > 0 })
            newlyResolvedWorkers = await UpsertWorkersAsync(con, tx, pendingWorkers.Values, nowUtc, ct);

        // 3. Binary COPY narrow 40-byte share payload
        const string copyQuery = @"COPY shares (blockheight, difficulty,
            networkdifficulty, miner_id, worker_id, created) FROM STDIN (FORMAT BINARY)";

        await using var writer = await con.BeginBinaryImportAsync(copyQuery, ct);
        foreach(var share in shares)
        {
            var minerId = newlyResolvedMiners != null && newlyResolvedMiners.TryGetValue(share.Miner, out var mId)
                ? mId
                : minerIdCache[share.Miner];

            var workerKey = (minerId, share.Worker ?? string.Empty);
            var workerId = newlyResolvedWorkers != null && newlyResolvedWorkers.TryGetValue(workerKey, out var wInfo)
                ? wInfo.WorkerId
                : workerCache[workerKey].WorkerId;

            await writer.StartRowAsync(ct);

            await writer.WriteAsync((long) share.BlockHeight, NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(share.Difficulty, NpgsqlDbType.Double, ct);
            await writer.WriteAsync(share.NetworkDifficulty, NpgsqlDbType.Double, ct);
            await writer.WriteAsync(minerId, NpgsqlDbType.Integer, ct);
            await writer.WriteAsync(workerId, NpgsqlDbType.Integer, ct);
            await writer.WriteAsync(AsUtc(share.Created), NpgsqlDbType.TimestampTz, ct);
        }

        await writer.CompleteAsync(ct);

        // Bound identity cache growth on long-lived nodes
        if(minerIdCache.Count > MaxIdentityCacheEntries)
            minerIdCache.Clear();

        if(workerCache.Count > MaxIdentityCacheEntries)
            workerCache.Clear();

        // Publish resolved IDs into cache only after COPY completes
        if(newlyResolvedMiners != null)
        {
            foreach(var kvp in newlyResolvedMiners)
                minerIdCache[kvp.Key] = kvp.Value;
        }

        if(newlyResolvedWorkers != null)
        {
            foreach(var kvp in newlyResolvedWorkers)
                workerCache[kvp.Key] = kvp.Value;
        }
    }

    private readonly record struct PendingWorkerUpsert(
        int MinerId,
        string WorkerName,
        string? Ip,
        string? UserAgent,
        DateTime LastSeenUtc);

    private static async Task<Dictionary<string, int>> UpsertMinersAsync(
        NpgsqlConnection con, NpgsqlTransaction? tx, string[] addresses, CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch(con, tx);

        var insertCmd = new NpgsqlBatchCommand(@"INSERT INTO miners (address)
            SELECT DISTINCT u FROM UNNEST(@addresses) AS u
            ON CONFLICT (address) DO NOTHING");
        insertCmd.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = addresses
        });
        batch.BatchCommands.Add(insertCmd);

        var selectCmd = new NpgsqlBatchCommand(@"SELECT id, address FROM miners WHERE address = ANY(@addresses)");
        selectCmd.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = addresses
        });
        batch.BatchCommands.Add(selectCmd);

        var result = new Dictionary<string, int>(addresses.Length, StringComparer.Ordinal);
        await using var reader = await batch.ExecuteReaderAsync(ct);

        do
        {
            while(await reader.ReadAsync(ct))
                result[reader.GetString(1)] = reader.GetInt32(0);
        } while(await reader.NextResultAsync(ct));

        return result;
    }

    private static async Task<Dictionary<(int MinerId, string WorkerName), CachedWorker>> UpsertWorkersAsync(
        NpgsqlConnection con, NpgsqlTransaction? tx, ICollection<PendingWorkerUpsert> entries, DateTime nowUtc, CancellationToken ct)
    {
        var count = entries.Count;
        var minerIds = new int[count];
        var names = new string[count];
        var ips = new string[count];
        var userAgents = new string[count];
        var lastSeen = new DateTime[count];

        var i = 0;
        foreach(var entry in entries)
        {
            minerIds[i] = entry.MinerId;
            names[i] = entry.WorkerName;
            ips[i] = entry.Ip ?? string.Empty;
            userAgents[i] = entry.UserAgent ?? string.Empty;
            lastSeen[i] = entry.LastSeenUtc;
            i++;
        }

        const string query = @"INSERT INTO workers (miner_id, name, last_ip, last_useragent, last_seen)
            SELECT miner_id, name, NULLIF(last_ip, ''), NULLIF(last_useragent, ''), last_seen
            FROM UNNEST(@minerIds, @names, @ips, @userAgents, @lastSeen)
                 AS t(miner_id, name, last_ip, last_useragent, last_seen)
            ON CONFLICT (miner_id, name) DO UPDATE SET
                last_ip = COALESCE(NULLIF(EXCLUDED.last_ip, ''), workers.last_ip),
                last_useragent = COALESCE(NULLIF(EXCLUDED.last_useragent, ''), workers.last_useragent),
                last_seen = GREATEST(workers.last_seen, EXCLUDED.last_seen)
            RETURNING id, miner_id, name, last_ip, last_useragent";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("minerIds", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = minerIds });
        cmd.Parameters.Add(new NpgsqlParameter("names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = names });
        cmd.Parameters.Add(new NpgsqlParameter("ips", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ips });
        cmd.Parameters.Add(new NpgsqlParameter("userAgents", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = userAgents });
        cmd.Parameters.Add(new NpgsqlParameter("lastSeen", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = lastSeen });

        var result = new Dictionary<(int, string), CachedWorker>(count);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            var workerId = reader.GetInt32(0);
            var minerId = reader.GetInt32(1);
            var name = reader.GetString(2);
            var lastIp = reader.IsDBNull(3) ? null : reader.GetString(3);
            var lastUa = reader.IsDBNull(4) ? null : reader.GetString(4);

            result[(minerId, name)] = new CachedWorker(workerId, lastIp, lastUa, nowUtc);
        }

        return result;
    }

    public IAsyncEnumerable<ShareWindowRow> StreamSharesBeforeAsync(
        NpgsqlConnection con, DateTime before, bool inclusive, CancellationToken ct = default)
    {
        return StreamSharesBeforeAsync(con, null, before, inclusive, ct);
    }

    public async IAsyncEnumerable<ShareWindowRow> StreamSharesBeforeAsync(
        NpgsqlConnection con, NpgsqlTransaction? tx, DateTime before, bool inclusive,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        const string queryInclusive = @"SELECT s.difficulty, s.networkdifficulty, m.address, s.created
            FROM shares s
            JOIN miners m ON m.id = s.miner_id
            WHERE s.created <= @before
            ORDER BY s.created DESC";

        const string queryExclusive = @"SELECT s.difficulty, s.networkdifficulty, m.address, s.created
            FROM shares s
            JOIN miners m ON m.id = s.miner_id
            WHERE s.created < @before
            ORDER BY s.created DESC";

        await using var cmd = new NpgsqlCommand(inclusive ? queryInclusive : queryExclusive, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.TimestampTz) { Value = AsUtc(before) });

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        while(await reader.ReadAsync(ct))
        {
            yield return new ShareWindowRow(
                reader.GetDouble(0),
                reader.GetDouble(1),
                reader.GetString(2),
                reader.GetDateTime(3));
        }
    }

    public IAsyncEnumerable<ShareSettlementRow> StreamSharesInRangeAsync(
        NpgsqlConnection con, DateTime afterExclusive, DateTime upToInclusive, CancellationToken ct = default)
    {
        return StreamSharesInRangeAsync(con, null, afterExclusive, upToInclusive, ct);
    }

    public async IAsyncEnumerable<ShareSettlementRow> StreamSharesInRangeAsync(
        NpgsqlConnection con, NpgsqlTransaction? tx, DateTime afterExclusive, DateTime upToInclusive,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        const string query = @"SELECT s.blockheight, s.difficulty, s.networkdifficulty, m.address, s.created
            FROM shares s
            JOIN miners m ON m.id = s.miner_id
            WHERE s.created > @after AND s.created <= @upTo
            ORDER BY s.created ASC";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.TimestampTz) { Value = AsUtc(afterExclusive) });
        cmd.Parameters.Add(new NpgsqlParameter("upTo", NpgsqlDbType.TimestampTz) { Value = AsUtc(upToInclusive) });

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        while(await reader.ReadAsync(ct))
        {
            yield return new ShareSettlementRow(
                (ulong) reader.GetInt64(0),
                reader.GetDouble(1),
                reader.GetDouble(2),
                reader.GetString(3),
                reader.GetDateTime(4));
        }
    }

    public async Task<double?> GetEffortBetweenCreatedAsync(
        NpgsqlConnection con, double shareConst, DateTime start, DateTime end, CancellationToken ct = default)
    {
        const string query = "SELECT SUM((difficulty * @shareConst) / networkdifficulty) FROM shares WHERE created > @start AND created < @end";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("shareConst", NpgsqlDbType.Double) { Value = shareConst });
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToDouble(result);
    }

    public async Task<double?> GetEffectiveAccumulatedShareDifficultyBetweenAsync(NpgsqlConnection con, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = "SELECT SUM(difficulty / networkdifficulty) FROM shares WHERE created > @start AND created < @end";

        await using var cmd = new NpgsqlCommand(query, con);
        cmd.Parameters.Add(new NpgsqlParameter("start", NpgsqlDbType.TimestampTz) { Value = AsUtc(start) });
        cmd.Parameters.Add(new NpgsqlParameter("end", NpgsqlDbType.TimestampTz) { Value = AsUtc(end) });

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToDouble(result);
    }

    public async Task<MinerWorkerHashes[]> GetHashAccumulationBetweenAsync(NpgsqlConnection con, DateTime start, DateTime end, CancellationToken ct)
    {
        const string query = @"SELECT agg.sum_diff, agg.cnt, agg.firstshare, agg.lastshare, m.address, w.name
            FROM (
                SELECT miner_id, worker_id,
                       SUM(difficulty) AS sum_diff,
                       COUNT(*) AS cnt,
                       MIN(created) AS firstshare,
                       MAX(created) AS lastshare
                FROM shares
                WHERE created >= @start AND created <= @end
                GROUP BY miner_id, worker_id
            ) agg
            JOIN miners m ON m.id = agg.miner_id
            JOIN workers w ON w.id = agg.worker_id";

        await using var cmd = new NpgsqlCommand(query, con);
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
                Worker = reader.GetString(5)
            });
        }

        return [.. list];
    }

    public async Task<string[]> GetRecentlyUsedIpAddressesAsync(NpgsqlConnection con, NpgsqlTransaction? tx, string miner, CancellationToken ct)
    {
        const string query = @"SELECT DISTINCT t.last_ip
            FROM (
                SELECT w.last_ip
                FROM workers w
                JOIN miners m ON m.id = w.miner_id
                WHERE m.address = @miner AND w.last_ip IS NOT NULL AND w.last_ip <> ''
                ORDER BY w.last_seen DESC
                LIMIT 100
            ) t";

        await using var cmd = new NpgsqlCommand(query, con, tx);
        cmd.Parameters.AddWithValue("miner", miner);

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
            list.Add(reader.GetString(0));

        return [.. list];
    }
}
