using Miningcore.Blockchain;
using Miningcore.Configuration;

namespace Miningcore.Api.Contracts;

public sealed record PagedResponse<T>(
    T[] Items,
    int Page,
    int PageSize,
    long TotalItems,
    int TotalPages,
    bool HasMore);

public static class PagedResponse
{
    public static PagedResponse<T> Create<T>(T[] items, int page, int pageSize, long totalItems)
    {
        var totalPages = totalItems == 0 ? 0 : (int) Math.Ceiling(totalItems / (double) pageSize);
        var hasMore = page + 1 < totalPages;
        return new PagedResponse<T>(items, page, pageSize, totalItems, totalPages, hasMore);
    }
}

public sealed record StratumPortInfo(
    string? ListenAddress,
    string? Name,
    double Difficulty,
    bool Tls,
    VarDiffConfig? VarDiff);

public sealed record PoolOverviewResponse(
    string? Network,
    string PoolAddress,
    decimal PoolFeePercent,
    string? PayoutScheme,
    long MinimumPayoutSats,
    Dictionary<int, StratumPortInfo> Ports,
    int ConnectedMiners,
    ulong PoolHashrate,
    int SharesPerSecond,
    BlockchainStats NetworkStats,
    uint TotalBlocks,
    long TotalPaidSats,
    DateTime? LastBlockTime,
    double CurrentEffort,
    AddressHashrateSummary[] TopAddresses);

public sealed record PoolHashratePoint(
    DateTime Created,
    float PoolHashrate,
    double NetworkHashrate,
    double NetworkDifficulty,
    int ConnectedMiners);

public sealed record BlockSummary(
    ulong BlockHeight,
    string? Hash,
    string Status,
    string? Type,
    double NetworkDifficulty,
    double ConfirmationProgress,
    double? Effort,
    long RewardSats,
    string TransactionId,
    string? MinerAddress,
    string? Source,
    DateTime Created);

public sealed record PayoutSummary(
    string Address,
    long AmountSats,
    string? TransactionId,
    DateTime Created);

public sealed record AddressHashrateSummary(
    string Address,
    double Hashrate,
    double SharesPerSecond);

public sealed record WorkerStats(
    double Hashrate,
    double SharesPerSecond);

public sealed record WorkerSnapshot(
    DateTime Created,
    Dictionary<string, WorkerStats> Workers);

public sealed record AddressOverviewResponse(
    string Address,
    double PendingShares,
    long PendingBalanceSats,
    long TotalPaidSats,
    long TodayPaidSats,
    PayoutSummary? LastPayout,
    WorkerSnapshot? Workers,
    WorkerSnapshot[] HashrateSamples);

public sealed record DailyEarningsEntry(
    DateTime Date,
    long AmountSats);

public sealed record LedgerEntry(
    string Address,
    long AmountSats,
    string? Usage,
    DateTime Created);

public sealed record AddressSettingsResponse(
    long PaymentThresholdSats);

public sealed record UpdateAddressSettingsRequest(
    string? IpAddress,
    long PaymentThresholdSats);

public sealed record AdminUpdateAddressSettingsRequest(
    long PaymentThresholdSats);
