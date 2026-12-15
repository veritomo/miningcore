using System.Globalization;
using System.Runtime.CompilerServices;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model.Projections;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PpsPlusPaymentSchemeTests : TestBase
{
    private static async IAsyncEnumerable<ShareSettlementRow> StreamShares(
        IEnumerable<ShareSettlementRow> rows,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return row;
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData(0UL, 5_000_000_000L)]
    [InlineData(209_999UL, 5_000_000_000L)]
    [InlineData(210_000UL, 2_500_000_000L)]
    [InlineData(419_999UL, 2_500_000_000L)]
    [InlineData(420_000UL, 1_250_000_000L)]
    [InlineData(839_999UL, 625_000_000L)]
    [InlineData(840_000UL, 312_500_000L)]
    [InlineData(1_050_000UL, 156_250_000L)]
    [InlineData(33UL * 210_000UL, 0L)]
    [InlineData(64UL * 210_000UL, 0L)]
    public void GetBlockSubsidySats_MatchesBitcoinHalvingSchedule(ulong blockHeight, long expectedSats)
    {
        Assert.Equal(expectedSats, BitcoinUtils.GetBlockSubsidySats(blockHeight));
    }

    [Fact]
    public async Task CalculateBaseSubsidyCreditsAsync_ComputesCreditsAcrossHalvingBoundaryWithFee()
    {
        var t0 = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        ShareSettlementRow[] rows =
        [
            new(839_999UL, 10.0, 100.0, "minerA", t0),                  // 0.1 * 625,000,000 * 0.98 = 61,250,000
            new(840_000UL, 20.0, 100.0, "minerB", t0.AddSeconds(10)),   // 0.2 * 312,500,000 * 0.98 = 61,250,000
        ];

        var result = await PPSPlusPaymentScheme.CalculateBaseSubsidyCreditsAsync(
            StreamShares(rows),
            static d => d,
            feeRate: 0.02m,
            new Dictionary<string, decimal>(),
            CancellationToken.None);

        Assert.Equal(2, result.ShareCount);
        Assert.Equal(t0.AddSeconds(10), result.MaxShareCreated);
        Assert.Equal(61_250_000L, result.WholeCredits["minerA"]);
        Assert.Equal(61_250_000L, result.WholeCredits["minerB"]);
        Assert.Equal(122_500_000L, result.TotalWholeSats);
        Assert.Equal(0m, result.RemainingFractionalSats["minerA"]);
        Assert.Equal(0m, result.RemainingFractionalSats["minerB"]);
    }

    [Fact]
    public async Task CalculateBaseSubsidyCreditsAsync_PreservesSubSatoshiCarryoverAcrossCycles()
    {
        var t0 = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

        // At block height 840_000 (subsidy = 312_500_000 sats) and netDiff = 1_000_000_000:
        // diff = 1.28 => exact credit per share = 1.28 / 1e9 * 312,500,000 = 0.4 sats.
        ShareSettlementRow[] singleShare =
        [
            new(840_000UL, 1.28, 1_000_000_000.0, "minerA", t0)
        ];

        var carryover = new Dictionary<string, decimal>();
        long cumulativeCredited = 0;

        for(var cycle = 0; cycle < 5; cycle++)
        {
            var result = await PPSPlusPaymentScheme.CalculateBaseSubsidyCreditsAsync(
                StreamShares(singleShare),
                static d => d,
                feeRate: 0m,
                carryover,
                CancellationToken.None);

            if(result.WholeCredits.TryGetValue("minerA", out var whole))
                cumulativeCredited += whole;

            carryover = result.RemainingFractionalSats;
        }

        // 5 * 0.4 = 2.0 satoshis exact with zero remainder left behind
        Assert.Equal(2L, cumulativeCredited);
        Assert.Equal(0m, carryover["minerA"]);
    }

    [Theory]
    [InlineData(840_000UL, 337_500_000L, 334_125_000L, "0.01", 309_375_000L, 24_750_000L)] // 3.125 BTC subsidy + 0.25 BTC fees @ 1% pool fee
    [InlineData(840_000UL, 312_500_000L, 309_375_000L, "0.01", 309_375_000L, 0L)]          // empty block (0 tx fees)
    [InlineData(840_000UL, 350_000_000L, 350_000_000L, "0.00", 312_500_000L, 37_500_000L)] // 0% fee pool
    public void ComputeFeeDistributionSplit_ConservesRemainingRewardExactly(
        ulong blockHeight,
        long totalBlockReward,
        long blockRewardRemaining,
        string feeRateText,
        long expectedNetReserve,
        long expectedTxFees)
    {
        var (netReserve, txFees) = PPSPlusPaymentScheme.ComputeFeeDistributionSplit(
            totalBlockReward,
            blockRewardRemaining,
            blockHeight,
            decimal.Parse(feeRateText, CultureInfo.InvariantCulture));

        Assert.Equal(expectedNetReserve, netReserve);
        Assert.Equal(expectedTxFees, txFees);
        Assert.Equal(blockRewardRemaining, netReserve + txFees);
    }

    [Fact]
    public void ComputeSafePruneWatermark_TakesMinimumWhenBothWatermarksExist()
    {
        var earlier = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var later = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

        Assert.Equal(earlier, PPSPlusPaymentScheme.ComputeSafePruneWatermark(earlier, later));
        Assert.Equal(earlier, PPSPlusPaymentScheme.ComputeSafePruneWatermark(later, earlier));
        Assert.Null(PPSPlusPaymentScheme.ComputeSafePruneWatermark(null, later));
        Assert.Null(PPSPlusPaymentScheme.ComputeSafePruneWatermark(earlier, null));
        Assert.Null(PPSPlusPaymentScheme.ComputeSafePruneWatermark(null, null));
    }
}
