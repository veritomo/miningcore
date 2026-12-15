using System.Text.Json;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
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
/// PPS+ (Pay Per Share Plus) payout scheme implementation.
/// Settles expected base block subsidy per accepted share deterministically into miner balances
/// with fractional satoshi carryover, and distributes realized transaction fees from confirmed
/// blocks pro-rata via a rolling PPLNS window.
/// </summary>
public sealed class PPSPlusPaymentScheme : IPayoutScheme
{
    public PPSPlusPaymentScheme(
        NpgsqlDataSource cf,
        ShareRepository shareRepo,
        BalanceRepository balanceRepo,
        PpsRepository ppsRepo,
        TimeProvider clock,
        ILogger<PPSPlusPaymentScheme> logger)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(ppsRepo);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(logger);

        this.cf = cf;
        this.shareRepo = shareRepo;
        this.balanceRepo = balanceRepo;
        this.ppsRepo = ppsRepo;
        this.clock = clock;
        this.logger = logger;
    }

    private readonly BalanceRepository balanceRepo;
    private readonly NpgsqlDataSource cf;
    private readonly PpsRepository ppsRepo;
    private readonly ShareRepository shareRepo;
    private readonly TimeProvider clock;
    private readonly ILogger<PPSPlusPaymentScheme> logger;

    private const int RetryCount = 4;

    public class Config
    {
        public decimal FeeWindowFactor { get; set; } = 2.0m;
        public int SettlementLagSeconds { get; set; } = 15;
    }

    internal readonly record struct PpsSettlementResult(
        long ShareCount,
        long TotalWholeSats,
        DateTime? MaxShareCreated,
        Dictionary<string, long> WholeCredits,
        Dictionary<string, decimal> RemainingFractionalSats);

    public async Task SettleSharesAsync(BitcoinPool pool, BitcoinPayoutHandler payoutHandler, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var config = ParseConfig(poolConfig);
        var feeRate = ComputeFeeRate(poolConfig);
        var halvingInterval = GetHalvingInterval(pool.Network);

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var settlementCutoff = nowUtc - TimeSpan.FromSeconds(Math.Max(0, config.SettlementLagSeconds));

        var initialWatermark = await cf.Run(con => ppsRepo.GetLastSettledCreatedAsync(con, null, ct), ct)
            ?? DateTime.UnixEpoch;

        if(settlementCutoff <= initialWatermark)
            return;

        var rawAccumulation = await RetryHelper.ExecuteWithRetryAsync(
            () => cf.Run(readCon =>
                AccumulateRawBaseCreditsAsync(
                    shareRepo.StreamSharesInRangeAsync(readCon, initialWatermark, settlementCutoff, ct),
                    payoutHandler.AdjustShareDifficulty,
                    feeRate,
                    halvingInterval,
                    ct), ct),
            RetryCount,
            _ => TimeSpan.Zero,
            RetryHelper.IsTransientDbException,
            OnPolicyRetry,
            ct);

        await cf.RunTx(async (con, tx) =>
        {
            var txWatermark = await ppsRepo.GetLastSettledCreatedAsync(con, tx, ct)
                ?? DateTime.UnixEpoch;

            if(settlementCutoff <= txWatermark)
                return;

            var activeAccumulation = txWatermark == initialWatermark
                ? rawAccumulation
                : await AccumulateRawBaseCreditsAsync(
                    shareRepo.StreamSharesInRangeAsync(con, tx, txWatermark, settlementCutoff, ct),
                    payoutHandler.AdjustShareDifficulty,
                    feeRate,
                    halvingInterval,
                    ct);

            if(activeAccumulation.RawCredits.Count > 0)
            {
                var addresses = activeAccumulation.RawCredits.Keys.ToArray();
                var priorFractional = await ppsRepo.GetFractionalAccrualsAsync(con, tx, addresses, ct);

                var settlement = ApplyFractionalCarryover(
                    activeAccumulation.ShareCount,
                    activeAccumulation.MaxShareCreated,
                    activeAccumulation.RawCredits,
                    priorFractional);

                foreach(var (address, wholeSats) in settlement.WholeCredits)
                {
                    if(wholeSats > 0)
                    {
                        await balanceRepo.AddAmountAsync(
                            con, tx, address, wholeSats,
                            $"PPS+ base subsidy settlement through {settlementCutoff:O}",
                            "pps-base");
                    }
                }

                await ppsRepo.UpsertFractionalAccrualsAsync(con, tx, settlement.RemainingFractionalSats, nowUtc, ct);

                if(settlement.TotalWholeSats > 0)
                {
                    await ppsRepo.RecordReserveEntryAsync(
                        con, tx, "pps_settlement", -settlement.TotalWholeSats, null,
                        $"Settled {settlement.ShareCount} shares through {settlementCutoff:O}",
                        nowUtc, ct);
                }

                logger.LogInformation(
                    "PPS+ settled {ShareCount} shares through {Cutoff:O}, crediting {Amount} across {AddressCount} addresses",
                    settlement.ShareCount, settlementCutoff, payoutHandler.FormatAmount(settlement.TotalWholeSats), settlement.WholeCredits.Count);
            }

            await ppsRepo.UpsertLastSettledCreatedAsync(con, tx, settlementCutoff, nowUtc, ct);
        }, ct: ct);
    }

    public async Task<DateTime?> UpdateBalancesAsync(NpgsqlConnection con, NpgsqlTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler,
        Block block, long blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var config = ParseConfig(poolConfig);
        var feeRate = ComputeFeeRate(poolConfig);
        var halvingInterval = GetHalvingInterval(pool.Network);
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        var (netBaseSubsidy, distributableTxFees) = ComputeFeeDistributionSplit(
            block.Reward, blockReward, block.BlockHeight, feeRate, halvingInterval);

        if(netBaseSubsidy > 0)
        {
            await ppsRepo.RecordReserveEntryAsync(
                con, tx, "block_subsidy", netBaseSubsidy, block.BlockHeight,
                $"Confirmed block {block.BlockHeight} net subsidy funded to PPS reserve",
                nowUtc, ct);
        }

        DateTime? feeWindowCutoff = null;
        if(distributableTxFees > 0)
        {
            var feeWindowFactor = config.FeeWindowFactor > 0m ? config.FeeWindowFactor : 2.0m;

            var calcResult = await PPLNSPaymentScheme.CalculateRewardsFromStreamAsync(
                shareRepo.StreamSharesBeforeAsync(con, tx, block.Created, inclusive: true, ct),
                payoutHandler.AdjustShareDifficulty,
                feeWindowFactor,
                distributableTxFees,
                ct);

            long totalFeePayout = 0;
            foreach(var (address, decimalReward) in calcResult.Rewards)
            {
                var amount = (long) Math.Floor(decimalReward);
                if(amount > 0)
                {
                    totalFeePayout += amount;
                    await balanceRepo.AddAmountAsync(
                        con, tx, address, amount,
                        $"PPS+ tx fee reward for block {block.BlockHeight}",
                        "pps-fees");
                }
            }

            feeWindowCutoff = calcResult.ShareCutOffDate;

            logger.LogInformation(
                "PPS+ block {BlockHeight}: credited {ReserveAmount} to reserve and {FeeAmount} in tx fees to {AddressCount} addresses",
                block.BlockHeight, payoutHandler.FormatAmount(netBaseSubsidy), payoutHandler.FormatAmount(totalFeePayout), calcResult.Rewards.Count);
        }
        else
        {
            logger.LogInformation(
                "PPS+ block {BlockHeight}: credited {ReserveAmount} to reserve (0 tx fees)",
                block.BlockHeight, payoutHandler.FormatAmount(netBaseSubsidy));
        }

        var lastSettled = await ppsRepo.GetLastSettledCreatedAsync(con, tx, ct);
        return ComputeSafePruneWatermark(feeWindowCutoff, lastSettled);
    }

    private static ulong GetHalvingInterval(BitcoinNetwork network) =>
        network == BitcoinNetwork.RegTest ? 150UL : BitcoinUtils.DefaultHalvingInterval;

    private static Config ParseConfig(PoolConfig poolConfig)
    {
        var payoutConfig = poolConfig.PaymentProcessing?.PayoutSchemeConfig;
        return payoutConfig?.Deserialize(MiningcoreJsonContext.Default.PpsPlusConfig) ?? new Config();
    }

    internal static decimal ComputeFeeRate(PoolConfig poolConfig)
    {
        if(poolConfig.RewardRecipients is not { Length: > 0 })
            return 0m;

        var totalPercent = 0m;
        foreach(var recipient in poolConfig.RewardRecipients)
        {
            if(recipient.Percentage > 0)
                totalPercent += recipient.Percentage;
        }

        return Math.Clamp(totalPercent / 100.0m, 0m, 1m);
    }

    internal static (long NetBaseSubsidyForReserve, long DistributableTxFees) ComputeFeeDistributionSplit(
        long totalBlockReward, long blockRewardRemaining, ulong blockHeight, decimal feeRate,
        ulong halvingInterval = BitcoinUtils.DefaultHalvingInterval)
    {
        var baseSubsidy = BitcoinUtils.GetBlockSubsidySats(blockHeight, halvingInterval);
        var effectiveBaseSubsidy = Math.Min(totalBlockReward, baseSubsidy);
        var netBaseSubsidy = (long) Math.Floor(effectiveBaseSubsidy * (1m - feeRate));
        var netBaseCapped = Math.Min(blockRewardRemaining, netBaseSubsidy);
        var distributableTxFees = Math.Max(0L, blockRewardRemaining - netBaseCapped);

        return (netBaseCapped, distributableTxFees);
    }

    internal static DateTime? ComputeSafePruneWatermark(DateTime? feeWindowCutoff, DateTime? lastSettledCreated)
    {
        if(!feeWindowCutoff.HasValue || !lastSettledCreated.HasValue)
            return null;

        return feeWindowCutoff.Value <= lastSettledCreated.Value
            ? feeWindowCutoff.Value
            : lastSettledCreated.Value;
    }

    internal static async Task<PpsSettlementResult> CalculateBaseSubsidyCreditsAsync(
        IAsyncEnumerable<ShareSettlementRow> shareStream,
        Func<double, double> adjustShareDifficulty,
        decimal feeRate,
        IReadOnlyDictionary<string, decimal> priorFractionalSats,
        CancellationToken ct,
        ulong halvingInterval = BitcoinUtils.DefaultHalvingInterval)
    {
        var raw = await AccumulateRawBaseCreditsAsync(shareStream, adjustShareDifficulty, feeRate, halvingInterval, ct);
        return ApplyFractionalCarryover(raw.ShareCount, raw.MaxShareCreated, raw.RawCredits, priorFractionalSats);
    }

    private readonly record struct RawAccumulation(
        long ShareCount,
        DateTime? MaxShareCreated,
        Dictionary<string, decimal> RawCredits);

    private static async Task<RawAccumulation> AccumulateRawBaseCreditsAsync(
        IAsyncEnumerable<ShareSettlementRow> shareStream,
        Func<double, double> adjustShareDifficulty,
        decimal feeRate,
        ulong halvingInterval,
        CancellationToken ct)
    {
        var rawCredits = new Dictionary<string, decimal>(StringComparer.Ordinal);
        long shareCount = 0;
        DateTime? maxCreated = null;
        var netMultiplier = Math.Clamp(1m - feeRate, 0m, 1m);

        await foreach(var share in shareStream.WithCancellation(ct))
        {
            shareCount++;
            if(!maxCreated.HasValue || share.Created > maxCreated.Value)
                maxCreated = share.Created;

            if(share.NetworkDifficulty <= 0)
                continue;

            var subsidySats = BitcoinUtils.GetBlockSubsidySats(share.BlockHeight, halvingInterval);
            if(subsidySats <= 0)
                continue;

            var adjustedDiff = adjustShareDifficulty(share.Difficulty);
            if(adjustedDiff <= 0)
                continue;

            var shareRatio = (decimal) adjustedDiff / (decimal) share.NetworkDifficulty;
            var credit = shareRatio * subsidySats * netMultiplier;
            if(credit <= 0m)
                continue;

            rawCredits[share.Miner] = rawCredits.TryGetValue(share.Miner, out var existing)
                ? existing + credit
                : credit;
        }

        return new RawAccumulation(shareCount, maxCreated, rawCredits);
    }

    private static PpsSettlementResult ApplyFractionalCarryover(
        long shareCount,
        DateTime? maxShareCreated,
        Dictionary<string, decimal> rawCredits,
        IReadOnlyDictionary<string, decimal> priorFractionalSats)
    {
        var wholeCredits = new Dictionary<string, long>(rawCredits.Count, StringComparer.Ordinal);
        var remainingFractional = new Dictionary<string, decimal>(rawCredits.Count, StringComparer.Ordinal);
        long totalWholeSats = 0;

        foreach(var (address, accrued) in rawCredits)
        {
            var prior = priorFractionalSats.TryGetValue(address, out var p) ? p : 0m;
            var total = accrued + prior;
            var whole = (long) Math.Floor(total);
            var remainder = decimal.Round(total - whole, 12, MidpointRounding.ToZero);

            if(whole > 0)
            {
                wholeCredits[address] = whole;
                totalWholeSats += whole;
            }

            remainingFractional[address] = remainder;
        }

        return new PpsSettlementResult(shareCount, totalWholeSats, maxShareCreated, wholeCredits, remainingFractional);
    }

    private void OnPolicyRetry(Exception ex, TimeSpan _, int retry)
    {
        logger.LogWarning(ex, "Retry {Retry} due to {Source}: {ExceptionType} ({Message})", retry, ex.Source, ex.GetType().Name, ex.Message);
    }
}
