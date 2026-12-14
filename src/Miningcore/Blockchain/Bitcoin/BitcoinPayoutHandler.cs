using System.Data;
using System.Data.Common;
using System.Text.Json;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Messaging;
using Miningcore.Notifications.Messages;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Rpc;
using Miningcore.Serialization;
using Miningcore.Time;
using Miningcore.Util;
using NLog;
using Polly;
using Block = Miningcore.Persistence.Model.Block;
using Contract = Miningcore.Contracts.Contract;
using static Miningcore.Util.ActionUtils;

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
        IMasterClock clock,
        IMessageBus messageBus)
    {
        Contract.RequiresNonNull(jsonSerializerOptions);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(messageBus);

        this.jsonSerializerOptions = jsonSerializerOptions;
        this.cf = cf;
        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;
        this.balanceRepo = balanceRepo;
        this.paymentRepo = paymentRepo;
        this.clock = clock;
        this.messageBus = messageBus;

        BuildFaultHandlingPolicy();
    }

    private readonly JsonSerializerOptions jsonSerializerOptions;
    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IPaymentRepository paymentRepo;
    private readonly IShareRepository shareRepo;
    private readonly IMasterClock clock;
    private readonly IMessageBus messageBus;
    private IAsyncPolicy faultPolicy;
    private RpcClient rpcClient;
    private ClusterConfig clusterConfig;
    private PoolConfig poolConfig;
    private ILogger logger;

    private const int RetryCount = 8;
    private const string LogCategory = "Bitcoin Payout Handler";

    private void BuildFaultHandlingPolicy()
    {
        faultPolicy = Policy
            .Handle<DbException>()
            .Or<TimeoutException>()
            .WaitAndRetryAsync(RetryCount, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)), OnRetry);
    }

    private void OnRetry(Exception ex, TimeSpan timeSpan, int retry, object context)
    {
        logger.Warn(() => $"[{LogCategory}] Retry {retry} in {timeSpan} due to: {ex}");
    }

    private async Task PersistPaymentsAsync(Balance[] balances, string transactionConfirmation)
    {
        Contract.RequiresNonNull(balances);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(transactionConfirmation));

        try
        {
            await faultPolicy.ExecuteAsync(async () =>
            {
                await cf.RunTx(async (con, tx) =>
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
                                Created = clock.Now,
                                TransactionConfirmationData = transactionConfirmation
                            };

                            await paymentRepo.InsertAsync(con, tx, payment);
                        }

                        logger.Info(() => $"[{LogCategory}] Resetting balance of {balance.Address}");
                        await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, balance.Address, -balance.Amount, "Balance reset after payment");
                    }
                });
            });
        }

        catch(Exception ex)
        {
            logger.Error(ex, () => $"[{LogCategory}] Failed to persist the following payments: " +
                $"{JsonSerializer.Serialize(balances.Where(x => x.Amount > 0).ToDictionary(x => x.Address, x => x.Amount), MiningcoreJson.Options)}");
            throw;
        }
    }

    private void NotifyPayoutSuccess(string poolId, Balance[] balances, string[] txHashes, decimal? txFee)
    {
        var explorerLinks = txHashes.Select(x => string.Format(BitcoinConstants.ExplorerTxLink, x)).ToArray();

        messageBus.SendMessage(new PaymentNotification(poolId, null, balances.Sum(x => x.Amount), BitcoinConstants.CoinSymbol, balances.Length, txHashes, explorerLinks, txFee));
    }

    private void NotifyPayoutFailure(string poolId, Balance[] balances, string error, Exception ex)
    {
        messageBus.SendMessage(new PaymentNotification(poolId, error ?? ex?.Message, balances.Sum(x => x.Amount), BitcoinConstants.CoinSymbol));
    }

    public Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;

        logger = LogUtil.GetPoolScopedLogger(typeof(BitcoinPayoutHandler), pc);

        rpcClient = new RpcClient(pc.Daemons.First(), jsonSerializerOptions, messageBus, pc.Id);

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
            // get a page full of blocks
            var page = blocks
                .Skip(i * pageSize)
                .Take(pageSize)
                .ToArray();

            // build command batch (block.TransactionConfirmationData is the hash of the blocks coinbase transaction)
            var batch = page.Select(block => new RpcRequest(BitcoinCommands.GetTransaction,
                new[] { block.TransactionConfirmationData })).ToArray();

            // execute batch
            var results = await rpcClient.ExecuteBatchAsync(logger, ct, batch);

            for(var j = 0; j < results.Length; j++)
            {
                var cmdResult = results[j];

                var transactionInfo = cmdResult.Response?.Deserialize<Transaction>(jsonSerializerOptions);
                var block = page[j];

                // check error
                if(cmdResult.Error != null)
                {
                    // Code -5 interpreted as "orphaned"
                    if(cmdResult.Error.Code == -5)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);

                        logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to daemon error {cmdResult.Error.Code}");

                        messageBus.NotifyBlockUnlocked(poolConfig.Id, block);
                    }

                    else
                        logger.Warn(() => $"[{LogCategory}] Daemon reports error '{cmdResult.Error.Message}' (Code {cmdResult.Error.Code}) for transaction {page[j].TransactionConfirmationData}");
                }

                // missing transaction details are interpreted as "orphaned"
                else if(transactionInfo?.Details == null || transactionInfo.Details.Length == 0)
                {
                    block.Status = BlockStatus.Orphaned;
                    block.Reward = 0;
                    result.Add(block);

                    logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned due to missing tx details");

                    messageBus.NotifyBlockUnlocked(poolConfig.Id, block);
                }

                else
                {
                    switch(transactionInfo.Details[0].Category)
                    {
                        case "immature":
                            // update progress
                            block.ConfirmationProgress = Math.Min(1.0d, (double) transactionInfo.Confirmations / minConfirmations);
                            block.Reward = transactionInfo.Amount;  // update actual block-reward from coinbase-tx
                            result.Add(block);

                            messageBus.NotifyBlockConfirmationProgress(poolConfig.Id, block);
                            break;

                        case "generate":
                            // matured and spendable coinbase transaction
                            block.Status = BlockStatus.Confirmed;
                            block.ConfirmationProgress = 1;
                            block.Reward = transactionInfo.Amount;  // update actual block-reward from coinbase-tx
                            result.Add(block);

                            logger.Info(() => $"[{LogCategory}] Unlocked block {block.BlockHeight} worth {FormatAmount(block.Reward)}");

                            messageBus.NotifyBlockUnlocked(poolConfig.Id, block);
                            break;

                        default:
                            logger.Info(() => $"[{LogCategory}] Block {block.BlockHeight} classified as orphaned. Category: {transactionInfo.Details[0].Category}");

                            block.Status = BlockStatus.Orphaned;
                            block.Reward = 0;
                            result.Add(block);

                            messageBus.NotifyBlockUnlocked(poolConfig.Id, block);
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

        // Distribute funds to configured reward recipients
        foreach(var recipient in poolConfig.RewardRecipients.Where(x => x.Percentage > 0))
        {
            var amount = block.Reward * (recipient.Percentage / 100.0m);
            var address = recipient.Address;

            blockRewardRemaining -= amount;

            // skip transfers from pool wallet to pool wallet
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

        // build args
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
                string.Empty, // default account
                amounts, // addresses and associated amounts
                1, // only spend funds covered by this many confirmations
                comment, // tx comment
                subtractFeesFrom, // distribute transaction fee equally over all recipients
            };
        }
        else
        {
            args = new object[]
            {
                string.Empty, // default account
                amounts, // addresses and associated amounts
            };
        }

        var didUnlockWallet = false;

        // send command
        tryTransfer:
        var result = await rpcClient.ExecuteAsync<string>(logger, BitcoinCommands.SendMany, ct, args);

        if(result.Error == null)
        {
            if(didUnlockWallet)
            {
                // lock wallet
                logger.Info(() => $"[{LogCategory}] Locking wallet");
                await rpcClient.ExecuteAsync<JsonElement?>(logger, BitcoinCommands.WalletLock, ct);
            }

            // check result
            var txId = result.Response;

            if(string.IsNullOrEmpty(txId))
                logger.Error(() => $"[{LogCategory}] {BitcoinCommands.SendMany} did not return a transaction id!");
            else
                logger.Info(() => $"[{LogCategory}] Payment transaction id: {txId}");

            await PersistPaymentsAsync(balances, txId);

            NotifyPayoutSuccess(poolConfig.Id, balances, new[] { txId }, null);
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
                        (object) 5 // unlock for N seconds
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

                NotifyPayoutFailure(poolConfig.Id, balances, $"{BitcoinCommands.SendMany} returned error: {result.Error.Message} code {result.Error.Code}", null);
            }
        }
    }

    public double AdjustShareDifficulty(double difficulty) => difficulty;

    public double AdjustBlockEffort(double effort) => effort;

    public string FormatAmount(decimal amount) => $"{amount:0.#####} {BitcoinConstants.CoinSymbol}";
}
