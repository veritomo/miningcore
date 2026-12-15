using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Notifications;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Rpc;
using Miningcore.Serialization;
using Miningcore.Util;
using Npgsql;
using Block = Miningcore.Persistence.Model.Block;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinPayoutHandler
{
    public BitcoinPayoutHandler(
        JsonSerializerOptions jsonSerializerOptions,
        NpgsqlDataSource cf,
        ShareRepository shareRepo,
        BlockRepository blockRepo,
        BalanceRepository balanceRepo,
        PaymentRepository paymentRepo,
        TimeProvider clock,
        MetricsPublisher metrics,
        ILoggerFactory loggerFactory)
    {
        Contract.RequiresNonNull(jsonSerializerOptions);
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(paymentRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(metrics);
        Contract.RequiresNonNull(loggerFactory);

        this.jsonSerializerOptions = jsonSerializerOptions;
        this.cf = cf;
        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;
        this.balanceRepo = balanceRepo;
        this.paymentRepo = paymentRepo;
        this.clock = clock;
        this.metrics = metrics;
        this.loggerFactory = loggerFactory;
    }

    private readonly JsonSerializerOptions jsonSerializerOptions;
    private readonly BalanceRepository balanceRepo;
    private readonly BlockRepository blockRepo;
    private readonly NpgsqlDataSource cf;
    private readonly PaymentRepository paymentRepo;
    private readonly ShareRepository shareRepo;
    private readonly TimeProvider clock;
    private readonly MetricsPublisher metrics;
    private readonly ILoggerFactory loggerFactory;
    private RpcClient rpcClient = null!;
    private ClusterConfig clusterConfig = null!;
    private PoolConfig poolConfig = null!;
    private ILogger logger = null!;

    private const int RetryCount = 8;
    private const string LogCategory = "Bitcoin Payout Handler";

    private void OnRetry(Exception ex, TimeSpan timeSpan, int retry)
    {
        logger.LogWarning(ex, "[{Category}] Retry {Retry} in {Delay}", LogCategory, retry, timeSpan);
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
                        if(!string.IsNullOrEmpty(transactionConfirmation) && (poolConfig.RewardRecipients?.All(x => x.Address != balance.Address) ?? true))
                        {
                            var payment = new Payment
                            {
                                Address = balance.Address,
                                Amount = balance.Amount,
                                Created = clock.GetUtcNow().UtcDateTime,
                                TransactionConfirmationData = transactionConfirmation
                            };

                            await paymentRepo.InsertAsync(con, tx, payment);
                        }

                        logger.LogInformation("[{Category}] Resetting balance of {Address}", LogCategory, balance.Address);
                        await balanceRepo.AddAmountAsync(con, tx, balance.Address, -balance.Amount, "Balance reset after payment");
                    }
                }),
                RetryCount,
                attempt => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                ex => ex is DbException or TimeoutException,
                OnRetry);
        }

        catch(Exception ex)
        {
            logger.LogError(ex, "[{Category}] Failed to persist payments: {Payments}", LogCategory,
                JsonSerializer.Serialize(balances.Where(x => x.Amount > 0).ToDictionary(x => x.Address, x => x.Amount),
                    MiningcoreJsonContext.Default.DictionaryStringInt64));
            throw;
        }
    }

    public Task ConfigureAsync(ClusterConfig cc, PoolConfig pc, CancellationToken ct)
    {
        Contract.RequiresNonNull(pc);

        poolConfig = pc;
        clusterConfig = cc;

        logger = loggerFactory.CreateLogger<BitcoinPayoutHandler>();

        rpcClient = new RpcClient(pc.Daemons.First(), jsonSerializerOptions, metrics);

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

                var transactionInfo = cmdResult.Response?.Deserialize(MiningcoreJsonContext.Default.Transaction);
                var block = page[j];

                if(cmdResult.Error != null)
                {
                    if(cmdResult.Error.Code == -5)
                    {
                        block.Status = BlockStatus.Orphaned;
                        block.Reward = 0;
                        result.Add(block);

                        logger.LogInformation("[{Category}] Block {Height} classified as orphaned due to daemon error {ErrorCode}",
                            LogCategory, block.BlockHeight, cmdResult.Error.Code);
                    }

                    else
                        logger.LogWarning("[{Category}] Daemon reports error '{Message}' (Code {Code}) for transaction {TxData}",
                            LogCategory, cmdResult.Error.Message, cmdResult.Error.Code, page[j].TransactionConfirmationData);
                }

                else if(transactionInfo?.Details == null || transactionInfo.Details.Length == 0)
                {
                    block.Status = BlockStatus.Orphaned;
                    block.Reward = 0;
                    result.Add(block);

                    logger.LogInformation("[{Category}] Block {Height} classified as orphaned due to missing tx details",
                        LogCategory, block.BlockHeight);
                }

                else
                {
                    switch(transactionInfo.Details[0].Category)
                    {
                        case "immature":
                            block.ConfirmationProgress = Math.Min(1.0d, (double) transactionInfo.Confirmations / minConfirmations);
                            block.Reward = BitcoinUtils.BtcToSatoshis(transactionInfo.Amount);
                            result.Add(block);
                            break;

                        case "generate":
                            block.Status = BlockStatus.Confirmed;
                            block.ConfirmationProgress = 1;
                            block.Reward = BitcoinUtils.BtcToSatoshis(transactionInfo.Amount);
                            result.Add(block);

                            logger.LogInformation("[{Category}] Unlocked block {Height} worth {Reward}",
                                LogCategory, block.BlockHeight, FormatAmount(block.Reward));
                            break;

                        default:
                            logger.LogInformation("[{Category}] Block {Height} classified as orphaned. Category: {TxCategory}",
                                LogCategory, block.BlockHeight, transactionInfo.Details[0].Category);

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

    public async Task<long> UpdateBlockRewardBalancesAsync(NpgsqlConnection con, NpgsqlTransaction tx, BitcoinPool pool, Block block, CancellationToken ct)
    {
        var blockRewardRemaining = block.Reward;

        foreach(var recipient in poolConfig.RewardRecipients?.Where(x => x.Percentage > 0) ?? [])
        {
            var amount = (long) Math.Floor(block.Reward * (recipient.Percentage / 100.0m));
            var address = recipient.Address;

            blockRewardRemaining -= amount;

            if(address != poolConfig.Address && amount > 0)
            {
                logger.LogInformation("Crediting {Address} with {Amount}", address, FormatAmount(amount));
                await balanceRepo.AddAmountAsync(con, tx, address, amount, $"Reward for block {block.BlockHeight}");
            }
        }

        return blockRewardRemaining;
    }

    public async Task PayoutAsync(BitcoinPool pool, Balance[] balances, CancellationToken ct)
    {
        Contract.RequiresNonNull(balances);

        var amounts = balances
            .Where(x => x.Amount > 0)
            .ToDictionary(x => x.Address, x => BitcoinUtils.SatoshisToBtc(x.Amount));

        if(amounts.Count == 0)
            return;

        logger.LogInformation("[{Category}] Paying {Amount} to {RecipientCount} addresses",
            LogCategory, FormatAmount(balances.Sum(x => x.Amount)), balances.Length);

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
                logger.LogInformation("[{Category}] Locking wallet", LogCategory);
                await rpcClient.ExecuteAsync<JsonElement?>(logger, BitcoinCommands.WalletLock, ct);
            }

            var txId = result.Response;

            if(string.IsNullOrEmpty(txId))
                logger.LogError("[{Category}] {Method} did not return a transaction id!", LogCategory, BitcoinCommands.SendMany);
            else
                logger.LogInformation("[{Category}] Payment transaction id: {TxId}", LogCategory, txId);

            await PersistPaymentsAsync(balances, txId);
        }
        else
        {
            if(result.Error.Code == (int) BitcoinRPCErrorCode.RPC_WALLET_UNLOCK_NEEDED && !didUnlockWallet)
            {
                var walletPassword = poolConfig.PaymentProcessing?.WalletPassword;
                if(!string.IsNullOrEmpty(walletPassword))
                {
                    logger.LogInformation("[{Category}] Unlocking wallet", LogCategory);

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

                    logger.LogError("[{Category}] {Method} returned error: {Message} code {Code}",
                        LogCategory, BitcoinCommands.WalletPassphrase, result.Error.Message, result.Error.Code);
                }
                else
                {
                    logger.LogError("[{Category}] Wallet is locked but walletPassword was not configured. Unable to send funds.", LogCategory);
                }
            }
            else
            {
                logger.LogError("[{Category}] {Method} returned error: {Message} code {Code}",
                    LogCategory, BitcoinCommands.SendMany, result.Error.Message, result.Error.Code);
            }
        }
    }

    public double AdjustShareDifficulty(double difficulty) => difficulty;

    public double AdjustBlockEffort(double effort) => effort;

    public string FormatAmount(long amount) =>
        $"{amount:N0} sats ({BitcoinUtils.SatoshisToBtc(amount):0.########} {BitcoinConstants.CoinSymbol})";
}
