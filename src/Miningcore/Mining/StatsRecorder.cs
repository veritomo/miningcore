using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Notifications;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Util;
using Npgsql;

namespace Miningcore.Mining;

public class StatsRecorder : BackgroundService
{
    public StatsRecorder(
        TimeProvider clock,
        NpgsqlDataSource cf,
        MetricsPublisher metrics,
        ClusterConfig clusterConfig,
        BitcoinPool pool,
        ShareRepository shareRepo,
        StatsRepository statsRepo,
        ILogger<StatsRecorder> logger)
    {
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(pool);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(statsRepo);
        Contract.RequiresNonNull(logger);

        this.clock = clock;
        this.cf = cf;
        this.metrics = metrics;
        this.pool = pool;
        this.shareRepo = shareRepo;
        this.statsRepo = statsRepo;
        this.logger = logger;

        updateInterval = TimeSpan.FromSeconds(clusterConfig.Statistics?.UpdateInterval ?? 120);
        gcInterval = TimeSpan.FromHours(clusterConfig.Statistics?.GcInterval ?? 4);
        hashrateCalculationWindow = TimeSpan.FromMinutes(clusterConfig.Statistics?.HashrateCalculationWindow ?? 10);
        cleanupDays = TimeSpan.FromDays(clusterConfig.Statistics?.CleanupDays ?? 180);
    }

    private readonly ILogger<StatsRecorder> logger;
    private readonly TimeProvider clock;
    private readonly StatsRepository statsRepo;
    private readonly NpgsqlDataSource cf;
    private readonly MetricsPublisher metrics;
    private readonly ShareRepository shareRepo;
    private readonly BitcoinPool pool;
    private readonly TimeSpan updateInterval;
    private readonly TimeSpan cleanupDays;
    private readonly TimeSpan gcInterval;
    private readonly TimeSpan hashrateCalculationWindow;
    private const int RetryCount = 4;

    private async Task UpdatePoolHashratesAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var timeFrom = now.Add(-hashrateCalculationWindow);

        if(ct.IsCancellationRequested)
            return;

        logger.LogInformation("Updating statistics for pool");

        var result = await RetryHelper.ExecuteWithRetryAsync(
            () => cf.Run(con => shareRepo.GetHashAccumulationBetweenAsync(con, timeFrom, now, ct), ct),
            RetryCount,
            _ => TimeSpan.Zero,
            RetryHelper.IsTransientDbException,
            OnPolicyRetry,
            ct);

        var byMiner = result.GroupBy(x => x.Miner).ToArray();

        if(result.Length > 0)
        {
            pool.PoolStats.ConnectedMiners = byMiner.Length;

            var poolHashTimeFrame = hashrateCalculationWindow.TotalSeconds;

            var poolHashesAccumulated = result.Sum(x => x.Sum);
            var poolHashrate = pool.HashrateFromShares(poolHashesAccumulated, poolHashTimeFrame);
            poolHashrate = Math.Floor(poolHashrate);
            pool.PoolStats.PoolHashrate = (ulong) poolHashrate;

            var poolHashesCountAccumulated = result.Sum(x => x.Count);
            pool.PoolStats.SharesPerSecond = (int) (poolHashesCountAccumulated / poolHashTimeFrame);

            metrics.RecordPoolHashrate(poolHashrate);
        }

        else
        {
            pool.PoolStats.ConnectedMiners = 0;
            pool.PoolStats.PoolHashrate = 0;
            pool.PoolStats.SharesPerSecond = 0;

            metrics.RecordPoolHashrate(0);

            logger.LogInformation("Reset performance stats for pool");
        }

        await cf.RunTx(async (con, tx) =>
        {
            var mapped = ModelMapper.ToPersistencePoolStats(now, pool.PoolStats, pool.NetworkStats);

            await statsRepo.InsertPoolStatsAsync(con, tx, mapped, ct);
        }, ct: ct);

        var previousMinerWorkerHashrates = await cf.Run(con =>
            statsRepo.GetPoolMinerWorkerHashratesAsync(con, ct), ct);

        var previousNonZeroMinerWorkers = new HashSet<(string Miner, string Worker)>(
            previousMinerWorkerHashrates.Select(static x => (x.Miner, x.Worker ?? string.Empty)));

        var currentNonZeroMinerWorkers = new HashSet<(string Miner, string Worker)>();
        var statsBatch = new List<MinerWorkerPerformanceStats>(result.Length);

        foreach(var minerHashes in byMiner)
        {
            if(ct.IsCancellationRequested)
                return;

            double minerTotalHashrate = 0;
            var miner = minerHashes.Key;

            var minFirstShare = DateTime.MaxValue;
            var maxLastShare = DateTime.MinValue;
            foreach(var item in minerHashes)
            {
                if(item.FirstShare < minFirstShare)
                    minFirstShare = item.FirstShare;
                if(item.LastShare > maxLastShare)
                    maxLastShare = item.LastShare;
            }

            var timeFrameBeforeFirstShare = (minFirstShare - timeFrom).TotalSeconds;
            var timeFrameAfterLastShare = (now - maxLastShare).TotalSeconds;
            var windowSeconds = hashrateCalculationWindow.TotalSeconds;
            var minerHashTimeFrame = windowSeconds;

            if(timeFrameBeforeFirstShare >= (windowSeconds * 0.1))
                minerHashTimeFrame = Math.Floor(windowSeconds - timeFrameBeforeFirstShare);

            if(timeFrameAfterLastShare >= (windowSeconds * 0.1))
                minerHashTimeFrame = Math.Floor(windowSeconds + timeFrameAfterLastShare);

            if((timeFrameBeforeFirstShare >= (windowSeconds * 0.1)) && (timeFrameAfterLastShare >= (windowSeconds * 0.1)))
                minerHashTimeFrame = windowSeconds - timeFrameBeforeFirstShare + timeFrameAfterLastShare;

            if(minerHashTimeFrame < 1)
                minerHashTimeFrame = 1;

            foreach(var item in minerHashes)
            {
                var worker = item.Worker ?? string.Empty;
                var minerHashrate = Math.Floor(pool.HashrateFromShares(item.Sum, minerHashTimeFrame));
                minerTotalHashrate += minerHashrate;
                var sharesPerSecond = Math.Round(item.Count / minerHashTimeFrame, 3);

                statsBatch.Add(new MinerWorkerPerformanceStats
                {
                    Miner = miner,
                    Worker = worker,
                    Hashrate = minerHashrate,
                    SharesPerSecond = sharesPerSecond,
                    Created = now
                });

                if(logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("Worker {WorkerKey}: {Hashrate}, {SharesPerSec} shares/sec",
                        !string.IsNullOrEmpty(worker) ? $"{miner}.{worker}" : miner,
                        FormatUtil.FormatHashrate(minerHashrate),
                        sharesPerSecond);

                currentNonZeroMinerWorkers.Add((miner, worker));
            }

            if(logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Miner {Miner}: {Hashrate}", miner, FormatUtil.FormatHashrate(minerTotalHashrate));
        }

        foreach(var (miner, worker) in previousNonZeroMinerWorkers)
        {
            if(currentNonZeroMinerWorkers.Contains((miner, worker)))
                continue;

            statsBatch.Add(new MinerWorkerPerformanceStats
            {
                Miner = miner,
                Worker = worker,
                Hashrate = 0,
                SharesPerSecond = 0,
                Created = now
            });

            if(logger.IsEnabled(LogLevel.Information))
            {
                if(string.IsNullOrEmpty(worker))
                    logger.LogInformation("Reset performance stats for miner {Miner}", miner);
                else
                    logger.LogInformation("Reset performance stats for miner {Miner}.{Worker}", miner, worker);
            }
        }

        if(statsBatch.Count > 0)
        {
            await cf.RunTx((con, tx) =>
                statsRepo.BatchInsertMinerWorkerPerformanceStatsAsync(con, tx, statsBatch, ct), ct: ct);
        }
    }

    private async Task StatsGcAsync(CancellationToken ct)
    {
        logger.LogInformation("Performing Stats GC");

        await cf.Run(async con =>
        {
            var cutOff = clock.GetUtcNow().UtcDateTime.Add(-cleanupDays);

            var rowCount = await statsRepo.DeletePoolStatsBeforeAsync(con, cutOff, ct);
            if(rowCount > 0)
                logger.LogInformation("Deleted {RowCount} old poolstats records", rowCount);

            rowCount = await statsRepo.DeleteMinerStatsBeforeAsync(con, cutOff, ct);
            if(rowCount > 0)
                logger.LogInformation("Deleted {RowCount} old minerstats records", rowCount);
        }, ct);

        logger.LogInformation("Stats GC complete");
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(updateInterval);

        do
        {
            try
            {
                await UpdatePoolHashratesAsync(ct);
            }

            catch(OperationCanceledException)
            {
                // ignored
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "Unhandled error updating pool hashrates");
            }
        } while(await timer.WaitForNextTickAsync(ct));
    }

    private async Task GcAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(gcInterval);

        do
        {
            try
            {
                await StatsGcAsync(ct);
            }

            catch(OperationCanceledException)
            {
                // ignored
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "Unhandled error during stats GC");
            }
        } while(await timer.WaitForNextTickAsync(ct));
    }

    private void OnPolicyRetry(Exception ex, TimeSpan _, int retry)
    {
        logger.LogWarning(ex, "Retry {Retry} due to {Source}: {ExceptionType} ({Message})", retry, ex.Source, ex.GetType().Name, ex.Message);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Online");

        // warm-up delay
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        await Task.WhenAll(
            UpdateAsync(stoppingToken),
            GcAsync(stoppingToken));

        logger.LogInformation("Offline");
    }
}
