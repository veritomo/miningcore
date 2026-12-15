using System.Runtime.CompilerServices;
using Miningcore.Payments.PaymentSchemes;
using Miningcore.Persistence.Model.Projections;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PplnsPaymentSchemeTests : TestBase
{
    private static async IAsyncEnumerable<ShareWindowRow> StreamShares(
        IEnumerable<ShareWindowRow> rows,
        Action? onAfterYieldAll = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return row;
            await Task.Yield();
        }

        onAfterYieldAll?.Invoke();
    }

    [Fact]
    public async Task CalculateRewardsFromStreamAsync_DistributesProportionallyAndStopsAtWindow()
    {
        var t0 = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        var enumeratedPastCutoff = false;

        async IAsyncEnumerable<ShareWindowRow> SharesWithGuard(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ShareWindowRow(50.0, 100.0, "minerA", t0);                 // score 0.5
            yield return new ShareWindowRow(100.0, 100.0, "minerB", t0.AddMinutes(-1)); // score 1.0 (total 1.5)
            yield return new ShareWindowRow(100.0, 100.0, "minerA", t0.AddMinutes(-2)); // capped at score 0.5 -> hits window 2.0
            await Task.Yield();

            enumeratedPastCutoff = true;
            yield return new ShareWindowRow(100.0, 100.0, "minerC", t0.AddMinutes(-3));
        }

        const long blockRewardSats = 312_500_000L; // 3.125 BTC
        const decimal window = 2.0m;

        var result = await PPLNSPaymentScheme.CalculateRewardsFromStreamAsync(
            SharesWithGuard(CancellationToken.None),
            static diff => diff,
            window,
            blockRewardSats,
            CancellationToken.None);

        Assert.False(enumeratedPastCutoff);
        Assert.Equal(t0.AddMinutes(-2), result.ShareCutOffDate);
        Assert.Equal(window, result.AccumulatedScore);
        Assert.Equal(blockRewardSats / 2m, result.Rewards["minerA"]);
        Assert.Equal(blockRewardSats / 2m, result.Rewards["minerB"]);
        Assert.False(result.Rewards.ContainsKey("minerC"));

        var totalPaidSats = result.Rewards.Values.Sum(x => (long) Math.Floor(x));
        Assert.True(totalPaidSats <= blockRewardSats);
        Assert.Equal(blockRewardSats, totalPaidSats);
    }

    [Fact]
    public async Task CalculateRewardsFromStreamAsync_UnderfilledWindow_ReturnsNullCutoff()
    {
        var t0 = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
        ShareWindowRow[] rows =
        [
            new(25.0, 100.0, "minerA", t0),                 // score 0.25
            new(50.0, 100.0, "minerB", t0.AddMinutes(-1)),  // score 0.50
        ];

        const long blockRewardSats = 312_500_000L;
        const decimal window = 2.0m;

        var result = await PPLNSPaymentScheme.CalculateRewardsFromStreamAsync(
            StreamShares(rows),
            static diff => diff,
            window,
            blockRewardSats,
            CancellationToken.None);

        Assert.Null(result.ShareCutOffDate);
        Assert.Equal(0.75m, result.AccumulatedScore);
        Assert.Equal(39_062_500m, result.Rewards["minerA"]);
        Assert.Equal(78_125_000m, result.Rewards["minerB"]);
    }

    [Fact]
    public async Task CalculateRewardsFromStreamAsync_EmptyStream_ReturnsEmptyRewardsAndNullCutoff()
    {
        var result = await PPLNSPaymentScheme.CalculateRewardsFromStreamAsync(
            StreamShares([]),
            static diff => diff,
            window: 2.0m,
            blockReward: 312_500_000L,
            CancellationToken.None);

        Assert.Null(result.ShareCutOffDate);
        Assert.Equal(0m, result.AccumulatedScore);
        Assert.Empty(result.Rewards);
        Assert.Empty(result.Shares);
    }
}
