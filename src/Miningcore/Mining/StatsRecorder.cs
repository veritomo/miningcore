using System.Collections.Concurrent;
using System.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Extensions;
using Miningcore.Mapping;
using Miningcore.Notifications;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;

namespace Miningcore.Mining;

public class StatsRecorder : BackgroundService
{
    public StatsRecorder(
        TimeProvider clock,
        IConnectionFactory cf,
        MetricsPublisher metrics,
        ClusterConfig clusterConfig,
        ConcurrentDictionary<string, BitcoinPool> pools,
        IShareRepository shareRepo,
        IStatsRepository statsRepo,
        ILogger<StatsRecorder> logger)
    {
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(pools);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(statsRepo);
        Contract.RequiresNonNull(logger);

        this.clock = clock;
        this.cf = cf;
        this.metrics = metrics;
        this.pools = pools;
        this.shareRepo = shareRepo;
        this.statsRepo = statsRepo;
        this.clusterConfig = clusterConfig;
        this.logger = logger;

        updateInterval = TimeSpan.FromSeconds(clusterConfig.Statistics?.UpdateInterval ?? 120);
        gcInterval = TimeSpan.FromHours(clusterConfig.Statistics?.GcInterval ?? 4);
        hashrateCalculationWindow = TimeSpan.FromMinutes(clusterConfig.Statistics?.HashrateCalculationWindow ?? 10);
        cleanupDays = TimeSpan.FromDays(clusterConfig.Statistics?.CleanupDays ?? 180);
    }

    private readonly ILogger<StatsRecorder> logger;
    private readonly TimeProvider clock;
    private readonly IStatsRepository statsRepo;
    private readonly IConnectionFactory cf;
    private readonly MetricsPublisher metrics;
    private readonly IShareRepository shareRepo;
    private readonly ClusterConfig clusterConfig;
    private readonly ConcurrentDictionary<string, BitcoinPool> pools;
    private readonly TimeSpan updateInterval;
    private readonly TimeSpan cleanupDays;
    private readonly TimeSpan gcInterval;
    private readonly TimeSpan hashrateCalculationWindow;
    private const int RetryCount = 4;

    private async Task UpdatePoolHashratesAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var timeFrom = now.Add(-hashrateCalculationWindow);

        var stats = new MinerWorkerPerformanceStats
        {
            Created = now
        };

        foreach(var poolId in pools.Keys)
        {
            if(ct.IsCancellationRequested)
                return;

            stats.PoolId = poolId;

            logger.LogInformation("[{PoolId}] Updating Statistics for pool", poolId);

            var pool = pools[poolId];

            var result = await RetryHelper.ExecuteWithRetryAsync(
                () => cf.Run(con => shareRepo.GetHashAccumulationBetweenAsync(con, poolId, timeFrom, now, ct)),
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

                metrics.RecordPoolHashrate(pool.Config.Id, poolHashrate);
            }

            else
            {
                pool.PoolStats.ConnectedMiners = 0;
                pool.PoolStats.PoolHashrate = 0;
                pool.PoolStats.SharesPerSecond = 0;

                metrics.RecordPoolHashrate(pool.Config.Id, 0);

                logger.LogInformation("[{PoolId}] Reset performance stats for pool", poolId);
            }

            await cf.RunTx(async (con, tx) =>
            {
                var mapped = ModelMapper.ToPersistencePoolStats(poolId, now, pool.PoolStats, pool.NetworkStats);

                await statsRepo.InsertPoolStatsAsync(con, tx, mapped, ct);
            });

            var previousMinerWorkerHashrates = await cf.Run(con =>
                statsRepo.GetPoolMinerWorkerHashratesAsync(con, poolId, ct));

            const char keySeparator = '.';

            static string BuildKey(string miner, string worker = null)
            {
                return !string.IsNullOrEmpty(worker) ? $"{miner}{keySeparator}{worker}" : miner;
            }

            var previousNonZeroMinerWorkers = new HashSet<string>(
                previousMinerWorkerHashrates.Select(x => BuildKey(x.Miner, x.Worker)));

            var currentNonZeroMinerWorkers = new HashSet<string>();

            foreach(var minerHashes in byMiner)
            {
                if(ct.IsCancellationRequested)
                    return;

                double minerTotalHashrate = 0;

                await cf.RunTx(async (con, tx) =>
                {
                    stats.Miner = minerHashes.Key;

                    currentNonZeroMinerWorkers.Add(BuildKey(stats.Miner));

                    foreach(var item in minerHashes)
                    {
                        stats.Hashrate = 0;
                        stats.SharesPerSecond = 0;

                        var timeFrameBeforeFirstShare = ((minerHashes.Min(x => x.FirstShare) - timeFrom).TotalSeconds);
                        var timeFrameAfterLastShare = ((now - minerHashes.Max(x => x.LastShare)).TotalSeconds);

                        var minerHashTimeFrame = hashrateCalculationWindow.TotalSeconds;

                        if(timeFrameBeforeFirstShare >= (hashrateCalculationWindow.TotalSeconds * 0.1))
                            minerHashTimeFrame = Math.Floor(hashrateCalculationWindow.TotalSeconds - timeFrameBeforeFirstShare);

                        if(timeFrameAfterLastShare >= (hashrateCalculationWindow.TotalSeconds * 0.1))
                            minerHashTimeFrame = Math.Floor(hashrateCalculationWindow.TotalSeconds + timeFrameAfterLastShare);

                        if((timeFrameBeforeFirstShare >= (hashrateCalculationWindow.TotalSeconds * 0.1)) && (timeFrameAfterLastShare >= (hashrateCalculationWindow.TotalSeconds * 0.1)))
                            minerHashTimeFrame = (hashrateCalculationWindow.TotalSeconds - timeFrameBeforeFirstShare + timeFrameAfterLastShare);

                        if(minerHashTimeFrame < 1)
                            minerHashTimeFrame = 1;

                        var minerHashrate = pool.HashrateFromShares(item.Sum, minerHashTimeFrame);
                        minerHashrate = Math.Floor(minerHashrate);
                        minerTotalHashrate += minerHashrate;
                        stats.Hashrate = minerHashrate;
                        stats.Worker = item.Worker;

                        stats.SharesPerSecond = Math.Round(item.Count / minerHashTimeFrame, 3);

                        await statsRepo.InsertMinerWorkerPerformanceStatsAsync(con, tx, stats, ct);

                        logger.LogInformation("[{PoolId}] Worker {WorkerKey}: {Hashrate}, {SharesPerSec} shares/sec",
                            poolId,
                            !string.IsNullOrEmpty(stats.Worker) ? $"{stats.Miner}.{stats.Worker}" : stats.Miner,
                            FormatUtil.FormatHashrate(minerHashrate),
                            stats.SharesPerSecond);

                        currentNonZeroMinerWorkers.Add(BuildKey(stats.Miner, stats.Worker));
                    }
                });

                logger.LogInformation("[{PoolId}] Miner {Miner}: {Hashrate}", poolId, stats.Miner, FormatUtil.FormatHashrate(minerTotalHashrate));
            }

            var orphanedHashrateForMinerWorker = previousNonZeroMinerWorkers.Except(currentNonZeroMinerWorkers).ToArray();

            if(orphanedHashrateForMinerWorker.Any())
            {
                async Task Action(IDbConnection con, IDbTransaction tx)
                {
                    stats.Hashrate = 0;
                    stats.SharesPerSecond = 0;

                    foreach(var item in orphanedHashrateForMinerWorker)
                    {
                        var parts = item.Split(keySeparator);
                        var miner = parts[0];
                        var worker = parts.Length > 1 ? parts[1] : null;

                        stats.Miner = miner;
                        stats.Worker = worker;

                        await statsRepo.InsertMinerWorkerPerformanceStatsAsync(con, tx, stats, ct);

                        if(string.IsNullOrEmpty(stats.Worker))
                            logger.LogInformation("[{PoolId}] Reset performance stats for miner {Miner}", poolId, stats.Miner);
                        else
                            logger.LogInformation("[{PoolId}] Reset performance stats for miner {Miner}.{Worker}", poolId, stats.Miner, stats.Worker);
                    }
                }

                await cf.RunTx(Action);
            }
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
        });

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

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("Online");

        // warm-up delay
        await Task.Delay(TimeSpan.FromSeconds(15), ct);

        await Task.WhenAll(
            UpdateAsync(ct),
            GcAsync(ct));

        logger.LogInformation("Offline");
    }
}
