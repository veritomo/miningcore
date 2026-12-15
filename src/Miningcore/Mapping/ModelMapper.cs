using System.Diagnostics.CodeAnalysis;
using Miningcore.Api.Contracts;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;
using Projections = Miningcore.Persistence.Model.Projections;

namespace Miningcore.Mapping;

public static class ModelMapper
{
    public static Persistence.Model.Share ToPersistenceShare(Blockchain.Share src) => new()
    {
        BlockHeight = (ulong) src.BlockHeight,
        Miner = src.Miner,
        Worker = src.Worker ?? string.Empty,
        UserAgent = src.UserAgent ?? string.Empty,
        Difficulty = src.Difficulty,
        NetworkDifficulty = src.NetworkDifficulty,
        IpAddress = src.IpAddress ?? string.Empty,
        Source = src.Source ?? string.Empty,
        Created = src.Created
    };

    public static Block ToPersistenceBlock(Blockchain.Share src) => new()
    {
        BlockHeight = (ulong) src.BlockHeight,
        NetworkDifficulty = src.NetworkDifficulty,
        TransactionConfirmationData = src.TransactionConfirmationData ?? string.Empty,
        Miner = src.Miner,
        Reward = src.BlockReward,
        Source = src.Source,
        Hash = src.BlockHash,
        Type = src.BlockType,
        Created = src.Created
    };

    public static PoolStats ToPersistencePoolStats(DateTime created, Mining.PoolStats poolStats, BlockchainStats networkStats) => new()
    {
        Created = created,
        ConnectedMiners = poolStats.ConnectedMiners,
        PoolHashrate = poolStats.PoolHashrate,
        SharesPerSecond = poolStats.SharesPerSecond,
        NetworkHashrate = networkStats.NetworkHashrate,
        NetworkDifficulty = networkStats.NetworkDifficulty,
        LastNetworkBlockTime = networkStats.LastNetworkBlockTime,
        BlockHeight = (long) networkStats.BlockHeight,
        ConnectedPeers = networkStats.ConnectedPeers
    };

    public static Mining.PoolStats ToMiningPoolStats(PoolStats? src) => src == null
        ? new Mining.PoolStats()
        : new Mining.PoolStats
        {
            ConnectedMiners = src.ConnectedMiners,
            PoolHashrate = (ulong) src.PoolHashrate,
            SharesPerSecond = src.SharesPerSecond
        };

    public static BlockchainStats ToBlockchainStats(PoolStats? src) => src == null
        ? new BlockchainStats()
        : new BlockchainStats
        {
            NetworkHashrate = src.NetworkHashrate,
            NetworkDifficulty = src.NetworkDifficulty,
            LastNetworkBlockTime = src.LastNetworkBlockTime,
            BlockHeight = (ulong) src.BlockHeight,
            ConnectedPeers = src.ConnectedPeers
        };

    public static StratumPortInfo ToStratumPortInfo(PoolEndpoint src) => new(
        src.ListenAddress,
        src.Name,
        src.Difficulty,
        src.Tls,
        src.VarDiff);

    public static PoolHashratePoint ToPoolHashratePoint(PoolStats src) => new(
        src.Created,
        src.PoolHashrate,
        src.NetworkHashrate,
        src.NetworkDifficulty,
        src.ConnectedMiners);

    public static BlockSummary ToBlockSummary(Block src) => new(
        src.BlockHeight,
        src.Hash,
        src.Status.ToString().ToLowerInvariant(),
        src.Type,
        src.NetworkDifficulty,
        src.ConfirmationProgress,
        src.Effort,
        src.Reward,
        src.TransactionConfirmationData,
        src.Miner,
        src.Source,
        src.Created);

    public static PayoutSummary ToPayoutSummary(Payment src) => new(
        src.Address,
        src.Amount,
        src.TransactionConfirmationData,
        src.Created);

    public static AddressHashrateSummary ToAddressHashrateSummary(MinerWorkerPerformanceStats src) => new(
        src.Miner,
        src.Hashrate,
        src.SharesPerSecond);

    [return: NotNullIfNotNull(nameof(src))]
    public static WorkerSnapshot? ToWorkerSnapshot(Projections.WorkerPerformanceStatsContainer? src) => src == null
        ? null
        : new WorkerSnapshot(
            src.Created,
            src.Workers.ToDictionary(
                static kvp => kvp.Key,
                static kvp => new WorkerStats(kvp.Value.Hashrate, kvp.Value.SharesPerSecond)));

    public static AddressOverviewResponse ToAddressOverviewResponse(
        string address,
        Projections.MinerStats src,
        WorkerSnapshot[] hashrateSamples) => new(
            address,
            src.PendingShares,
            src.PendingBalance,
            src.TotalPaid,
            src.TodayPaid,
            src.LastPayment != null ? ToPayoutSummary(src.LastPayment) : null,
            ToWorkerSnapshot(src.Performance),
            hashrateSamples);

    public static DailyEarningsEntry ToDailyEarningsEntry(Projections.AmountByDate src) => new(
        src.Date,
        src.Amount);

    public static LedgerEntry ToLedgerEntry(BalanceChange src) => new(
        src.Address,
        src.Amount,
        src.Usage,
        src.Created);

    public static AddressSettingsResponse ToAddressSettingsResponse(MinerSettings src) => new(
        src.PaymentThreshold);
}
