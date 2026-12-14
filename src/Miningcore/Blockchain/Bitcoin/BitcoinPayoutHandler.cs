using System.Data;
using System.Data.Common;
using System.Text.Json;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Notifications;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Serialization;
using Miningcore.Util;
using NLog;
using Block = Miningcore.Persistence.Model.Block;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinPayoutHandler
{
    public BitcoinPayoutHandler(
        JsonSerializerOptions jsonSerializerOptions,
        IConnectionFactory cf,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        IPaymentRepository paymentRepo,
        TimeProvider clock,
        MetricsPublisher metrics)
    {
        Contract.RequiresNonNull(jsonSerializerOptions);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(metrics);

        this.jsonSerializerOptions = jsonSerializerOptions;
        this.cf = cf;
        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;
        this.balanceRepo = balanceRepo;
        this.paymentRepo = paymentRepo;
        this.clock = clock;
        this.metrics = metrics;
    }

    private readonly JsonSerializerOptions jsonSerializerOptions;
    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IPaymentRepository paymentRepo;
    private readonly IShareRepository shareRepo;
    private readonly TimeProvider clock;
    private readonly MetricsPublisher metrics;
    private RpcClient rpcClient;
    private ClusterConfig clusterConfig;
    private PoolConfig poolConfig;
    private ILogger logger;

    private const int RetryCount = 8;
    private const string LogCategory = "Bitcoin Payout Handler";

    private void OnRetry(Exception ex, TimeSpan timeSpan, int retry)
    {
        logger.Warn(() => $"[{LogCategory}] Retry {retry} in {timeSpan} due to: {ex}");
    }

    private async Task PersistPaymentsAsync(Balance[] balances, string transactionConfirmation)
    {
        Contract.RequiresNonNull(balances);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(transactionConfirmation));

        try
        {
            await RetryHelper.ExecuteWithRetryAsync(
                () => cf.RunTx(async (con, tx) =>
                {
                    foreach(var balance in balances)
                    {
                        if(!string.IsNullOrEmpty(transactionConfirmation) && poolConfig.RewardRecipients.All(x => x.Address != balance.Address))
                        {
                            var payment = new Payment
                            {
                                PoolId = poolConfig.Id,
                                Coin = BitcoinConstants.CoinSymbol,
                                Address = balance.Address,
                                Amount = balance.Amount,
                                Created = clock.GetUtcNow().UtcDateTime,
                                TransactionConfirmationData = transactionConfirmation
                            };

                            await paymentRepo.InsertAsync(con, tx, payment);
                        }

                        logger.Info(() => $"[{LogCategory}] Resetting balance of {balance.Address}");
                        await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, balance.Address, -balance.Amount, "Balance reset after payment");
                    }
                }),
                RetryCount,
                attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                ex => ex is DbException or TimeoutException,
                OnRetry);
        }

        catch(Exception ex)
        {
            logger.Error(ex, () => $"[{LogCategory}] Failed to persist the following payments: " +
                $"{JsonSerializer.Serialize(balances.Where(x => x.Amount > 0).ToDictionary(x => x.Address, x => x.Amount), MiningcoreJson.Options)}");
            throw;
        }
    }

    public Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinPayoutHandler), pc);

        rpcClient = new RpcClient(pc.Daemons.First(), jsonSerializerOptions, metrics, pc.Id);

        return Task.CompletedTask;
    }

    public async Task<Block[]> ClassifyBlocksAsync(BitcoinPool pool, Block[] blocks, CancellationToken ct)
    {
        Contract.RequiresNonNull(poolConfig);
        Contract.RequiresNonNull(blocks);

        var pageSize = 100;
        var pageCount = (int) Math.Ceiling(blocks.Length / (double) pageSize);
        var result = new List<Block>();
        var minConfirmations = poolConfig.MinimumConfirmations ?? BitcoinConstants.CoinbaseMinConfimations;

        for(var i = 0; i < pageCount; i++)
        {
            var page = blocks
                .Skip(i * pageSize)
                .Take(pageSize)
                .ToArray();

            var batch = page.Select(block => new RpcRequest(BitcoinCommands.GetTransaction,
                new[] { block.TransactionConfirmationData })).ToArray();

            var results = await rpcClient.ExecuteBatchAsync(logger, ct, batch);

            for(var j = 0; j < results.Length; j++)
            {
                var cmdResult = results[j];

                var transactionInfo = cmdResult.Response?.Deserialize<Transaction>(jsonSerializerOptions);
                var block = page[j];

                if(cmdResult.Error != null)
                {
                    if(cmdResult.Error.Code == -5)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);

                        logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to daemon error {cmdResult.Error.Code}");
                    }

                    else
                        logger.Warn(() => $"[{LogCategory}] Daemon reports error '{cmdResult.Error.Message}' (Code {cmdResult.Error.Code}) for transaction {page[j].TransactionConfirmationData}");
                }

                else if(transactionInfo?.Details == null || transactionInfo.Details.Length == 0)
                {
                    block.Status = BlockStatus.Orphaned;
                    block.Reward = 0;
                    result.Add(block);

                    logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to missing tx details");
                }

                else
                {
                    switch(transactionInfo.Details[0].Category)
                    {
                        case "immature":
                            block.ConfirmationProgress = Math.Min(1.0d, (double) transactionInfo.Confirmations / minConfirmations);
                            block.Reward = transactionInfo.Amount;
                            result.Add(block);
                            break;

                        case "generate":
                            block.Status = BlockStatus.Confirmed;
                            block.ConfirmationProgress = 1;
                            block.Reward = transactionInfo.Amount;
                            result.Add(block);

                            logger.Info(() => $"[{LogCategory}] Unlocked block {block.BlockHeight} worth {FormatAmount(block.Reward)}");
                            break;

                        default:
                            logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned. Category: {transactionInfo.Details[0].Category}");

                            block.Status = BlockStatus.Orphaned;
                            block.Reward = 0;
                            result.Add(block);
                            break;
                    }
                }
            }
        }

        return result.ToArray();
    }

    public async Task<decimal> UpdateBlockRewardBalancesAsync(IDbConnection con, IDbTransaction tx, BitcoinPool pool, Block block, CancellationToken ct)
    {
        var blockRewardRemaining = block.Reward;

        foreach(var recipient in poolConfig.RewardRecipients.Where(x => x.Percentage > 0))
        {
            var amount = block.Reward * (recipient.Percentage / 100.0m);
            var address = recipient.Address;

            blockRewardRemaining -= amount;

            if(address != poolConfig.Address)
            {
                logger.Info(() => $"Crediting {address} with {FormatAmount(amount)}");
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for block {block.BlockHeight}");
            }
        }

        return blockRewardRemaining;
    }

    public async Task PayoutAsync(BitcoinPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        var amounts = balances
            .Where(x => x.Amount > 0)
            .ToDictionary(x => x.Address, x => Math.Round(x.Amount, 4));

        if(amounts.Count == 0)
            return;

        logger.Info(() => $"[{LogCategory}] Paying {FormatAmount(balances.Sum(x => x.Amount))} to {balances.Length} addresses");

        object[] args;

        var identifier = !string.IsNullOrEmpty(clusterConfig.PaymentProcessing?.CoinbaseString) ?
            clusterConfig.PaymentProcessing.CoinbaseString.Trim() : "Miningcore";

        var comment = $"{identifier} Payment";

        if(poolConfig.PaymentProcessing?.MinersPayTxFees == true)
        {
            var subtractFeesFrom = amounts.Keys.ToArray();

            args = new object[]
            {
                string.Empty,
                amounts,
                1,
                comment,
                subtractFeesFrom,
            };
        }
        else
        {
            args = new object[]
            {
                string.Empty,
                amounts,
            };
        }

        var didUnlockWallet = false;

        tryTransfer:
        var result = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendMany, ct, args);

        if(result.Error == null)
        {
            if(didUnlockWallet)
            {
                logger.Info(() => $"[{LogCategory}] Locking wallet");
                await rpcClient.ExecuteAsync<JsonElement?>(logger, BitcoinCommands.WalletLock, ct);
            }

            var txId = result.Response;

            if(string.IsNullOrEmpty(txId))
                logger.Error(() => $"[{LogCategory}] {BitcoinCommands.SendMany} did not return a transaction id!");
            else
                logger.Info(() => $"[{LogCategory}] Payment transaction id: {txId}");

            await PersistPaymentsAsync(balances, txId);
        }
        else
        {
            if(result.Error.Code == (int) BitcoinRPCErrorCode.RPC_WALLET_UNLOCK_NEEDED && !didUnlockWallet)
            {
                var walletPassword = poolConfig.PaymentProcessing?.WalletPassword;
                if(!string.IsNullOrEmpty(walletPassword))
                {
                    logger.Info(() => $"[{LogCategory}] Unlocking wallet");

                    var unlockResult = await rpcClient.ExecuteAsync<JsonElement?>(logger, BitcoinCommands.WalletPassphrase, ct, new[]
                    {
                        walletPassword,
                        (object) 5
                    });

                    if(unlockResult.Error == null)
                    {
                        didUnlockWallet = true;
                        goto tryTransfer;
                    }

                    logger.Error(() => $"[{LogCategory}] {BitcoinCommands.WalletPassphrase} returned error: {result.Error.Message} code {result.Error.Code}");
                }
                else
                {
                    logger.Error(() => $"[{LogCategory}] Wallet is locked but walletPassword was not configured. Unable to send funds.");
                }
            }
            else
            {
                logger.Error(() => $"[{LogCategory}] {BitcoinCommands.SendMany} returned error: {result.Error.Message} code {result.Error.Code}");
            }
        }
    }

    public double AdjustShareDifficulty(double difficulty) => difficulty;

    public double AdjustBlockEffort(double effort) => effort;

    public string FormatAmount(decimal amount) => $"{amount:0.#####} {BitcoinConstants.CoinSymbol}";
}
