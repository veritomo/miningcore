using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments;

public class PayoutManager : BackgroundService
{
    public PayoutManager(
        IServiceProvider serviceProvider,
        NpgsqlDataSource cf,
        BlockRepository blockRepo,
        ShareRepository shareRepo,
        BalanceRepository balanceRepo,
        ClusterConfig clusterConfig,
        BitcoinPool pool,
        ILogger<PayoutManager> logger)
    {
        Contract.RequiresNonNull(serviceProvider);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(pool);
        Contract.RequiresNonNull(logger);

        this.serviceProvider = serviceProvider;
        this.cf = cf;
        this.blockRepo = blockRepo;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.clusterConfig = clusterConfig;
        this.pool = pool;
        this.logger = logger;

        interval = TimeSpan.FromSeconds(clusterConfig.PaymentProcessing?.Interval is > 0 ?
            clusterConfig.PaymentProcessing.Interval : 600);
    }

    private readonly ILogger<PayoutManager> logger;
    private readonly BalanceRepository balanceRepo;
    private readonly BlockRepository blockRepo;
    private readonly NpgsqlDataSource cf;
    private readonly IServiceProvider serviceProvider;
    private readonly ShareRepository shareRepo;
    private readonly TimeSpan interval;
    private readonly BitcoinPool pool;
    private readonly ClusterConfig clusterConfig;

#if !DEBUG
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan initialRunDelay = TimeSpan.FromSeconds(15);
#endif

    private async Task ProcessPoolAsync(CancellationToken ct)
    {
        var poolConfig = clusterConfig.Pool;
        if(poolConfig.PaymentProcessing?.Enabled != true)
            return;

        logger.LogInformation("Processing payments");

        try
        {
            var handler = serviceProvider.GetRequiredService<BitcoinPayoutHandler>();
            await handler.ConfigureAsync(clusterConfig, poolConfig, ct);

            var scheme = serviceProvider.GetRequiredKeyedService<IPayoutScheme>(poolConfig.PaymentProcessing.PayoutScheme);

            await scheme.SettleSharesAsync(pool, handler, ct);
            await UpdatePoolBalancesAsync(handler, scheme, ct);
            await PayoutPoolBalancesAsync(poolConfig, handler, ct);
        }

        catch(InvalidOperationException ex)
        {
            logger.LogError(ex.InnerException ?? ex, "Payment processing failed");
        }

        catch(AggregateException ex)
        {
            switch(ex.InnerException)
            {
                case HttpRequestException httpEx:
                    logger.LogError("Payment processing failed: {Message}", httpEx.Message);
                    break;

                default:
                    logger.LogError(ex.InnerException, "Payment processing failed");
                    break;
            }
        }

        catch(Exception ex)
        {
            logger.LogError(ex, "Payment processing failed");
        }
    }

    private async Task UpdatePoolBalancesAsync(BitcoinPayoutHandler handler, IPayoutScheme scheme, CancellationToken ct)
    {
        var pendingBlocks = await cf.Run(con => blockRepo.GetPendingBlocksForPoolAsync(con, ct), ct);
        var updatedBlocks = await handler.ClassifyBlocksAsync(pool, pendingBlocks, ct);

        if(updatedBlocks.Length > 0)
        {
            foreach(var block in updatedBlocks.OrderBy(x => x.Created))
            {
                logger.LogInformation("Processing payments for block {BlockHeight}", block.BlockHeight);

                if(!block.Effort.HasValue)
                    await CalculateBlockEffortAsync(block, handler, ct);

                DateTime? shareCutOffDate = null;

                await cf.RunTx(async (con, tx) =>
                {
                    switch(block.Status)
                    {
                        case BlockStatus.Confirmed:
                            var blockReward = await handler.UpdateBlockRewardBalancesAsync(con, tx, pool, block, ct);

                            shareCutOffDate = await scheme.UpdateBalancesAsync(con, tx, pool, handler, block, blockReward, ct);
                            await blockRepo.UpdateBlockAsync(con, tx, block);
                            break;

                        case BlockStatus.Orphaned:
                        case BlockStatus.Pending:
                            await blockRepo.UpdateBlockAsync(con, tx, block);
                            break;
                    }
                }, ct: ct);

                if(shareCutOffDate.HasValue)
                {
                    try
                    {
                        var dropped = await cf.Run(con => shareRepo.PrunePartitionsBeforeAsync(con, shareCutOffDate.Value, ct), ct);
                        if(dropped > 0)
                            logger.LogInformation("Dropped {DroppedPartitions} expired share partition(s) before {CutOffDate:O}", dropped, shareCutOffDate.Value);
                    }
                    catch(OperationCanceledException) when(ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch(Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to prune expired share partitions before {CutOffDate:O}", shareCutOffDate.Value);
                    }
                }
            }
        }

        else
            logger.LogInformation("No updated blocks");
    }

    private async Task PayoutPoolBalancesAsync(PoolConfig config, BitcoinPayoutHandler handler, CancellationToken ct)
    {
        var poolBalancesOverMinimum = await cf.Run(con =>
            balanceRepo.GetPoolBalancesOverThresholdAsync(con, config.PaymentProcessing!.MinimumPayment, ct), ct);

        if(poolBalancesOverMinimum.Length > 0)
            await handler.PayoutAsync(pool, poolBalancesOverMinimum, ct);
        else
            logger.LogInformation("No balances over configured minimum payout");
    }

    private async Task CalculateBlockEffortAsync(Block block, BitcoinPayoutHandler handler, CancellationToken ct)
    {
        var from = DateTime.MinValue;
        var to = block.Created;

        var lastBlock = await cf.Run(con => blockRepo.GetBlockBeforeAsync(con,
        [
            BlockStatus.Confirmed,
            BlockStatus.Orphaned,
            BlockStatus.Pending,
        ], block.Created, ct), ct);

        if(lastBlock != null)
            from = lastBlock.Created;

        block.Effort = await cf.Run(con =>
            shareRepo.GetEffectiveAccumulatedShareDifficultyBetweenAsync(con, from, to, ct), ct);

        if(block.Effort.HasValue)
            block.Effort = handler.AdjustBlockEffort(block.Effort.Value);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Online");

        // Allow pool to come up before the first payment processing run
        await Task.Delay(initialRunDelay, stoppingToken);

        using var timer = new PeriodicTimer(interval);

        do
        {
            try
            {
                await ProcessPoolAsync(stoppingToken);
            }

            catch(OperationCanceledException)
            {
                // ignored
            }

            catch(Exception ex)
            {
                logger.LogError(ex, "Unhandled error processing payouts");
            }
        } while(await timer.WaitForNextTickAsync(stoppingToken));

        logger.LogInformation("Offline");
    }
}
