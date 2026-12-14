using System.Data;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Serialization;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Payments.PaymentSchemes;

/// <summary>
/// PPLNS payout scheme implementation
/// </summary>
// ReSharper disable once InconsistentNaming
public class PPLNSPaymentScheme : IPayoutScheme
{
    public PPLNSPaymentScheme(
        IConnectionFactory cf,
        IShareRepository shareRepo,
        IBlockRepository blockRepo,
        IBalanceRepository balanceRepo,
        ILogger<PPLNSPaymentScheme> logger)
    {
        Contract.RequiresNonNull(cf);
        Contract.RequiresNonNull(shareRepo);
        Contract.RequiresNonNull(blockRepo);
        Contract.RequiresNonNull(balanceRepo);
        Contract.RequiresNonNull(logger);

        this.cf = cf;
        this.shareRepo = shareRepo;
        this.blockRepo = blockRepo;
        this.balanceRepo = balanceRepo;
        this.logger = logger;
    }

    private readonly IBalanceRepository balanceRepo;
    private readonly IBlockRepository blockRepo;
    private readonly IConnectionFactory cf;
    private readonly IShareRepository shareRepo;
    private readonly ILogger<PPLNSPaymentScheme> logger;

    private const int RetryCount = 4;

    private class Config
    {
        public decimal Factor { get; set; }
    }

    #region IPayoutScheme

    public async Task UpdateBalancesAsync(IDbConnection con, IDbTransaction tx, BitcoinPool pool, BitcoinPayoutHandler payoutHandler,
        Block block, decimal blockReward, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var payoutConfig = poolConfig.PaymentProcessing.PayoutSchemeConfig;

        // PPLNS window (see https://bitcointalk.org/index.php?topic=39832)
        var window = payoutConfig?.Deserialize<Config>(MiningcoreJson.Options)?.Factor ?? 2.0m;

        // calculate rewards
        var shares = new Dictionary<string, double>();
        var rewards = new Dictionary<string, decimal>();
        var shareCutOffDate = await CalculateRewardsAsync(pool, payoutHandler, window, block, blockReward, shares, rewards, ct);

        // update balances
        foreach(var address in rewards.Keys)
        {
            var amount = rewards[address];

            if(amount > 0)
            {
                logger.LogInformation("Crediting {Address} with {Amount} for {ShareQty} ({Shares}) shares for block {BlockHeight}",
                    address, payoutHandler.FormatAmount(amount), FormatUtil.FormatQuantity(shares[address]), shares[address], block.BlockHeight);
                await balanceRepo.AddAmountAsync(con, tx, poolConfig.Id, address, amount, $"Reward for {FormatUtil.FormatQuantity(shares[address])} shares for block {block.BlockHeight}");
            }
        }

        // delete discarded shares
        if(shareCutOffDate.HasValue)
        {
            var cutOffCount = await shareRepo.CountSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct);

            if(cutOffCount > 0)
            {
                await LogDiscardedSharesAsync(ct, poolConfig, block, shareCutOffDate.Value);

                logger.LogInformation("Deleting {CutOffCount} discarded shares before {CutOffDate:O}", cutOffCount, shareCutOffDate.Value);
                await shareRepo.DeleteSharesBeforeAsync(con, tx, poolConfig.Id, shareCutOffDate.Value, ct);
            }
        }

        // diagnostics
        var totalShareCount = shares.Values.ToList().Sum(x => new decimal(x));
        var totalRewards = rewards.Values.ToList().Sum(x => x);

        if(totalRewards > 0)
            logger.LogInformation("{ShareQty} ({RoundedShares}) shares contributed to a total payout of {TotalPayout} ({Percent:0.00}% of block reward) to {AddressCount} addresses",
                FormatUtil.FormatQuantity((double) totalShareCount), Math.Round(totalShareCount, 2), payoutHandler.FormatAmount(totalRewards), totalRewards / blockReward * 100, rewards.Keys.Count);
    }

    private async Task LogDiscardedSharesAsync(CancellationToken ct, PoolConfig poolConfig, Block block, DateTime value)
    {
        var before = value;
        var pageSize = 50000;
        var currentPage = 0;
        var shares = new Dictionary<string, double>();

        while(true)
        {
            logger.LogInformation("Fetching page {Page} of discarded shares for pool {PoolId}, block {BlockHeight}", currentPage, poolConfig.Id, block.BlockHeight);

            var page = await RetryHelper.ExecuteWithRetryAsync(
                () => cf.Run(con => shareRepo.ReadSharesBeforeAsync(con, poolConfig.Id, before, false, pageSize, ct)),
                RetryCount,
                _ => TimeSpan.Zero,
                RetryHelper.IsTransientDbException,
                OnPolicyRetry,
                ct);

            currentPage++;

            for(var i = 0; i < page.Length; i++)
            {
                var share = page[i];
                var address = share.Miner;

                // record attributed shares for diagnostic purposes
                if(!shares.ContainsKey(address))
                    shares[address] = share.Difficulty;
                else
                    shares[address] += share.Difficulty;
            }

            if(page.Length < pageSize)
                break;

            before = page[^1].Created;
        }

        if(shares.Keys.Count > 0)
        {
            // sort addresses by shares
            var addressesByShares = shares.Keys.OrderByDescending(x => shares[x]);

            logger.LogInformation("{ShareQty} ({TotalShares}) total discarded shares, block {BlockHeight}",
                FormatUtil.FormatQuantity(shares.Values.Sum()), shares.Values.Sum(), block.BlockHeight);

            foreach(var address in addressesByShares)
                logger.LogInformation("{Address} = {ShareQty} ({Shares}) discarded shares, block {BlockHeight}",
                    address, FormatUtil.FormatQuantity(shares[address]), shares[address], block.BlockHeight);
        }
    }

    #endregion // IPayoutScheme

    private async Task<DateTime?> CalculateRewardsAsync(BitcoinPool pool, BitcoinPayoutHandler payoutHandler, decimal window, Block block, decimal blockReward,
        Dictionary<string, double> shares, Dictionary<string, decimal> rewards, CancellationToken ct)
    {
        var poolConfig = pool.Config;
        var done = false;
        var before = block.Created;
        var inclusive = true;
        var pageSize = 50000;
        var currentPage = 0;
        var accumulatedScore = 0.0m;
        var blockRewardRemaining = blockReward;
        DateTime? shareCutOffDate = null;

        while(!done && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Fetching page {Page} of shares for pool {PoolId}, block {BlockHeight}", currentPage, poolConfig.Id, block.BlockHeight);

            var page = await RetryHelper.ExecuteWithRetryAsync(
                () => cf.Run(con => shareRepo.ReadSharesBeforeAsync(con, poolConfig.Id, before, inclusive, pageSize, ct)),
                RetryCount,
                _ => TimeSpan.Zero,
                RetryHelper.IsTransientDbException,
                OnPolicyRetry,
                ct);

            inclusive = false;
            currentPage++;

            for(var i = 0; !done && i < page.Length; i++)
            {
                var share = page[i];

                var address = share.Miner;
                var shareDiffAdjusted = payoutHandler.AdjustShareDifficulty(share.Difficulty);

                // record attributed shares for diagnostic purposes
                if(!shares.ContainsKey(address))
                    shares[address] = shareDiffAdjusted;
                else
                    shares[address] += shareDiffAdjusted;

                var score = (decimal) (shareDiffAdjusted / share.NetworkDifficulty);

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

                // this should never happen
                if(blockRewardRemaining <= 0 && !done)
                    throw new OverflowException("blockRewardRemaining < 0");

                if(reward > 0)
                {
                    // accumulate miner reward
                    if(!rewards.ContainsKey(address))
                        rewards[address] = reward;
                    else
                        rewards[address] += reward;
                }
            }

            if(page.Length < pageSize)
                break;

            before = page[^1].Created;
        }

        logger.LogInformation("Balance-calculation for pool {PoolId}, block {BlockHeight} completed with accumulated score {Score:0.####} ({Percent:0.#}%)",
            poolConfig.Id, block.BlockHeight, accumulatedScore, (accumulatedScore / window) * 100);

        return shareCutOffDate;
    }

    private void OnPolicyRetry(Exception ex, TimeSpan _, int retry)
    {
        logger.LogWarning(ex, "Retry {Retry} due to {Source}: {ExceptionType} ({Message})", retry, ex.Source, ex.GetType().Name, ex.Message);
    }
}
