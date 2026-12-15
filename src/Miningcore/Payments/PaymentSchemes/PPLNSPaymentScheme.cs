using System.Text.Json;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Extensions;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Model.Projections;
using Miningcore.Persistence.Postgres.Repositories;
using Miningcore.Serialization;
using Miningcore.Util;
using Npgsql;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments.PaymentSchemes;

/// <summary>
/// PPLNS payout scheme implementation
/// </summary>
public class PPLNSPaymentScheme : IPayoutScheme
{
    public PPLNSPaymentScheme(
        NpgsqlDataSource cf,
        ShareRepository shareRepo,
        BalanceRepository balanceRepo,
        ILogger<PPLNSPaymentScheme> logger)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(logger);

        this.cf = cf;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.logger = logger;
    }

    private readonly BalanceRepository balanceRepo;
    private readonly NpgsqlDataSource cf;
    private readonly ShareRepository shareRepo;
    private readonly ILogger<PPLNSPaymentScheme> logger;

    private const int RetryCount = 4;

    public class Config
    {
        public decimal Factor { get; set; }
    }

    internal readonly record struct PplnsCalculationResult(
        DateTime? ShareCutOffDate,
        decimal AccumulatedScore,
        Dictionary<string, double> Shares,
        Dictionary<string, decimal> Rewards);

    #region IPayoutScheme

    public async Task<DateTime?> UpdateBalancesAsync(NpgsqlConnection con, NpgsqlTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler,
        Block block, long blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var payoutConfig = poolConfig.PaymentProcessing?.PayoutSchemeConfig;

        // PPLNS window (see https://bitcointalk.org/index.php?topic=39832)
        var window = payoutConfig?.Deserialize(MiningcoreJsonContext.Default.PplnsConfig)?.Factor ?? 2.0m;

        // stream shares and calculate rewards
        var calcResult = await RetryHelper.ExecuteWithRetryAsync(
            () => cf.Run(readCon =>
                CalculateRewardsFromStreamAsync(
                    shareRepo.StreamSharesBeforeAsync(readCon, block.Created, inclusive: true, ct),
                    payoutHandler.AdjustShareDifficulty,
                    window,
                    blockReward,
                    ct), ct),
            RetryCount,
            _ => TimeSpan.Zero,
            RetryHelper.IsTransientDbException,
            OnPolicyRetry,
            ct);

        logger.LogInformation("Balance-calculation for block {BlockHeight} completed with accumulated score {Score:0.####} ({Percent:0.#}%)",
            block.BlockHeight, calcResult.AccumulatedScore, (calcResult.AccumulatedScore / window) * 100);

        // update balances
        long totalRewards = 0;

        foreach(var address in calcResult.Rewards.Keys)
        {
            var amount = (long) Math.Floor(calcResult.Rewards[address]);

            if(amount > 0)
            {
                totalRewards += amount;
                logger.LogInformation("Crediting {Address} with {Amount} for {ShareQty} ({Shares}) shares for block {BlockHeight}",
                    address, payoutHandler.FormatAmount(amount), FormatUtil.FormatQuantity(calcResult.Shares[address]), calcResult.Shares[address], block.BlockHeight);
                await balanceRepo.AddAmountAsync(con, tx, address, amount, $"Reward for {FormatUtil.FormatQuantity(calcResult.Shares[address])} shares for block {block.BlockHeight}");
            }
        }

        // diagnostics
        var totalShareCount = 0m;
        foreach(var value in calcResult.Shares.Values)
            totalShareCount += (decimal) value;

        if(totalRewards > 0)
            logger.LogInformation("{ShareQty} ({RoundedShares}) shares contributed to a total payout of {TotalPayout} ({Percent:0.00}% of block reward) to {AddressCount} addresses",
                FormatUtil.FormatQuantity((double) totalShareCount), Math.Round(totalShareCount, 2), payoutHandler.FormatAmount(totalRewards), (decimal) totalRewards / blockReward * 100, calcResult.Rewards.Keys.Count);

        return calcResult.ShareCutOffDate;
    }

    #endregion // IPayoutScheme

    internal static async Task<PplnsCalculationResult> CalculateRewardsFromStreamAsync(
        IAsyncEnumerable<ShareWindowRow> shareStream,
        Func<double, double> adjustShareDifficulty,
        decimal window,
        long blockReward,
        CancellationToken ct)
    {
        var shares = new Dictionary<string, double>(StringComparer.Ordinal);
        var rewards = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var accumulatedScore = 0.0m;
        var blockRewardRemaining = (decimal) blockReward;
        DateTime? shareCutOffDate = null;

        await foreach(var share in shareStream.WithCancellation(ct))
        {
            var address = share.Miner;
            var shareDiffAdjusted = adjustShareDifficulty(share.Difficulty);

            shares[address] = shares.TryGetValue(address, out var existingShares)
                ? existingShares + shareDiffAdjusted
                : shareDiffAdjusted;

            var score = (decimal) (shareDiffAdjusted / share.NetworkDifficulty);
            var done = false;

            // if accumulated score would cross threshold, cap it to the remaining value
            if(accumulatedScore + score >= window)
            {
                score = window - accumulatedScore;
                shareCutOffDate = share.Created;
                done = true;
            }

            // calculate reward
            var reward = score * blockReward / window;
            accumulatedScore += score;
            blockRewardRemaining -= reward;

            if(blockRewardRemaining <= 0 && !done)
                throw new OverflowException("blockRewardRemaining < 0");

            if(reward > 0)
            {
                rewards[address] = rewards.TryGetValue(address, out var existingReward)
                    ? existingReward + reward
                    : reward;
            }

            if(done)
                break;
        }

        return new PplnsCalculationResult(shareCutOffDate, accumulatedScore, shares, rewards);
    }

    private void OnPolicyRetry(Exception ex, TimeSpan _, int retry)
    {
        logger.LogWarning(ex, "Retry {Retry} due to {Source}: {ExceptionType} ({Message})", retry, ex.Source, ex.GetType().Name, ex.Message);
    }
}
