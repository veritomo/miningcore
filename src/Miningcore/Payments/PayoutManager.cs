using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments;

public class PayoutManager : BackgroundService
{
    public PayoutManager(
        IServiceProvider serviceProvider,
        IConnectionFactory cf,
        IBlockRepository blockRepo,
        IShareRepository shareRepo,
        IBalanceRepository balanceRepo,
        ClusterConfig clusterConfig,
        ConcurrentDictionary<string, BitcoinPool> pools,
        ILogger<PayoutManager> logger)
    {
        Contract.RequiresNonNull(serviceProvider);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(pools);
        Contract.RequiresNonNull(logger);

        this.serviceProvider = serviceProvider;
        this.cf = cf;
        this.blockRepo = blockRepo;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.clusterConfig = clusterConfig;
        this.pools = pools;
        this.logger = logger;

        interval = TimeSpan.FromSeconds(clusterConfig.PaymentProcessing.Interval > 0 ?
            clusterConfig.PaymentProcessing.Interval : 600);
    }

    private readonly ILogger<PayoutManager> logger;
    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IServiceProvider serviceProvider;
    private readonly IShareRepository shareRepo;
    private readonly TimeSpan interval;
    private readonly ConcurrentDictionary<string, BitcoinPool> pools;
    private readonly ClusterConfig clusterConfig;

#if !DEBUG
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromSeconds(15);
#endif

    private async Task ProcessPoolsAsync(CancellationToken ct)
    {
        foreach(var pool in pools.Values.ToArray().Where(x => x.Config.Enabled && x.Config.PaymentProcessing.Enabled))
        {
            var poolConfig = pool.Config;

            logger.LogInformation("Processing payments for pool {PoolId}", poolConfig.Id);

            try
            {
                var handler = serviceProvider.GetRequiredService<BitcoinPayoutHandler>();
                await handler.ConfigureAsync(clusterConfig, poolConfig, ct);

                var scheme = serviceProvider.GetRequiredKeyedService<IPayoutScheme>(poolConfig.PaymentProcessing.PayoutScheme);

                await UpdatePoolBalancesAsync(pool, poolConfig, handler, scheme, ct);
                await PayoutPoolBalancesAsync(pool, poolConfig, handler, ct);
            }

            catch(InvalidOperationException ex)
            {
                logger.LogError(ex.InnerException ?? ex, "[{PoolId}] Payment processing failed", poolConfig.Id);
            }

            catch(AggregateException ex)
            {
                switch(ex.InnerException)
                {
                    case HttpRequestException httpEx:
                        logger.LogError("[{PoolId}] Payment processing failed: {Message}", poolConfig.Id, httpEx.Message);
                        break;

                    default:
                        logger.LogError(ex.InnerException, "[{PoolId}] Payment processing failed", poolConfig.Id);
                        break;
                }
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "[{PoolId}] Payment processing failed", poolConfig.Id);
            }
        }
    }

    private async Task UpdatePoolBalancesAsync(BitcoinPool pool, PoolConfig poolConfig, BitcoinPayoutHandler handler, IPayoutScheme scheme, CancellationToken ct)
    {
        var pendingBlocks = await cf.Run(con => blockRepo.GetPendingBlocksForPoolAsync(con, poolConfig.Id));
        var updatedBlocks = await handler.ClassifyBlocksAsync(pool, pendingBlocks, ct);

        if(updatedBlocks.Any())
        {
            foreach(var block in updatedBlocks.OrderBy(x => x.Created))
            {
                logger.LogInformation("Processing payments for pool {PoolId}, block {BlockHeight}", poolConfig.Id, block.BlockHeight);

                await cf.RunTx(async (con, tx) =>
                {
                    if(!block.Effort.HasValue)
                        await CalculateBlockEffortAsync(pool, poolConfig, block, handler, ct);

                    switch(block.Status)
                    {
                        case BlockStatus.Confirmed:
                            var blockReward = await handler.UpdateBlockRewardBalancesAsync(con, tx, pool, block, ct);

                            await scheme.UpdateBalancesAsync(con, tx, pool, handler, block, blockReward, ct);
                            await blockRepo.UpdateBlockAsync(con, tx, block);
                            break;

                        case BlockStatus.Orphaned:
                        case BlockStatus.Pending:
                            await blockRepo.UpdateBlockAsync(con, tx, block);
                            break;
                    }
                });
            }
        }

        else
            logger.LogInformation("No updated blocks for pool {PoolId}", poolConfig.Id);
    }

    private async Task PayoutPoolBalancesAsync(BitcoinPool pool, PoolConfig config, BitcoinPayoutHandler handler, CancellationToken ct)
    {
        var poolBalancesOverMinimum = await cf.Run(con =>
            balanceRepo.GetPoolBalancesOverThresholdAsync(con, config.Id, config.PaymentProcessing.MinimumPayment));

        if(poolBalancesOverMinimum.Length > 0)
            await handler.PayoutAsync(pool, poolBalancesOverMinimum, ct);
        else
            logger.LogInformation("No balances over configured minimum payout for pool {PoolId}", config.Id);
    }

    private async Task CalculateBlockEffortAsync(BitcoinPool pool, PoolConfig poolConfig, Block block, BitcoinPayoutHandler handler, CancellationToken ct)
    {
        var from = DateTime.MinValue;
        var to = block.Created;

        var lastBlock = await cf.Run(con => blockRepo.GetBlockBeforeAsync(con, poolConfig.Id, new[]
        {
            BlockStatus.Confirmed,
            BlockStatus.Orphaned,
            BlockStatus.Pending,
        }, block.Created));

        if(lastBlock != null)
            from = lastBlock.Created;

        block.Effort = await cf.Run(con =>
            shareRepo.GetEffectiveAccumulatedShareDifficultyBetweenAsync(con, pool.Config.Id, from, to, ct));

        if(block.Effort.HasValue)
            block.Effort = handler.AdjustBlockEffort(block.Effort.Value);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("Online");

        // Allow all pools to actually come up before the first payment processing run
        await Task.Delay(initialRunDelay, ct);

        using var timer = new PeriodicTimer(interval);

        do
        {
            try
            {
                await ProcessPoolsAsync(ct);
            }

            catch(OperationCanceledException)
            {
                // ignored
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "Unhandled error processing payouts");
            }
        } while(await timer.WaitForNextTickAsync(ct));

        logger.LogInformation("Offline");
    }
}
