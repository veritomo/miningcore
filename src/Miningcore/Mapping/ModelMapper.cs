using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Persistence.Model;
using ApiResponses = Miningcore.Api.Responses;
using PgEntities = Miningcore.Persistence.Postgres.Entities;
using Projections = Miningcore.Persistence.Model.Projections;

namespace Miningcore.Mapping;

public static class ModelMapper
{
    public static Persistence.Model.Share ToPersistenceShare(Blockchain.Share src) => new()
    {
        PoolId = src.PoolId,
        BlockHeight = (ulong) src.BlockHeight,
        Miner = src.Miner,
        Worker = src.Worker,
        UserAgent = src.UserAgent,
        Difficulty = src.Difficulty,
        NetworkDifficulty = src.NetworkDifficulty,
        IpAddress = src.IpAddress,
        Source = src.Source,
        Created = src.Created
    };

    public static Block ToPersistenceBlock(Blockchain.Share src) => new()
    {
        PoolId = src.PoolId,
        BlockHeight = (ulong) src.BlockHeight,
        NetworkDifficulty = src.NetworkDifficulty,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Miner = src.Miner,
        Reward = src.BlockReward,
        Source = src.Source,
        Hash = src.BlockHash,
        Type = src.BlockType,
        Created = src.Created
    };

    public static PoolStats ToPersistencePoolStats(string poolId, DateTime created, Mining.PoolStats poolStats, BlockchainStats networkStats) => new()
    {
        PoolId = poolId,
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

    // Persistence Model <-> Postgres Entity

    public static Persistence.Model.Share ToModel(PgEntities.Share src) => new()
    {
        PoolId = src.PoolId,
        BlockHeight = (ulong) src.BlockHeight,
        Miner = src.Miner,
        Worker = src.Worker,
        UserAgent = src.UserAgent,
        Difficulty = src.Difficulty,
        NetworkDifficulty = src.NetworkDifficulty,
        IpAddress = src.IpAddress,
        Source = src.Source,
        Created = src.Created
    };

    public static PgEntities.Block ToEntity(Block src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        BlockHeight = (long) src.BlockHeight,
        NetworkDifficulty = src.NetworkDifficulty,
        Status = src.Status.ToString().ToLowerInvariant(),
        Type = src.Type,
        ConfirmationProgress = src.ConfirmationProgress,
        Effort = src.Effort,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Miner = src.Miner,
        Reward = src.Reward,
        Source = src.Source,
        Hash = src.Hash,
        Created = src.Created
    };

    public static Block ToModel(PgEntities.Block src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        BlockHeight = (ulong) src.BlockHeight,
        NetworkDifficulty = src.NetworkDifficulty,
        Status = Enum.Parse<BlockStatus>(src.Status, ignoreCase: true),
        Type = src.Type,
        ConfirmationProgress = src.ConfirmationProgress,
        Effort = src.Effort,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Miner = src.Miner,
        Reward = src.Reward,
        Source = src.Source,
        Hash = src.Hash,
        Created = src.Created
    };

    public static Balance ToModel(PgEntities.Balance src) => new()
    {
        PoolId = src.PoolId,
        Address = src.Address,
        Amount = src.Amount,
        Created = src.Created,
        Updated = src.Updated
    };

    public static BalanceChange ToModel(PgEntities.BalanceChange src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        Address = src.Address,
        Amount = src.Amount,
        Usage = src.Usage,
        Created = src.Created
    };

    public static PgEntities.Payment ToEntity(Payment src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        Coin = src.Coin,
        Address = src.Address,
        Amount = src.Amount,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Created = src.Created
    };

    public static Payment ToModel(PgEntities.Payment src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        Coin = src.Coin,
        Address = src.Address,
        Amount = src.Amount,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Created = src.Created
    };

    public static MinerSettings? ToModel(PgEntities.MinerSettings? src) => src == null
        ? null
        : new MinerSettings
        {
            PoolId = src.PoolId,
            Address = src.Address,
            PaymentThreshold = src.PaymentThreshold,
            Created = src.Created,
            Updated = src.Updated
        };

    public static PgEntities.PoolStats ToEntity(PoolStats src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        ConnectedMiners = src.ConnectedMiners,
        PoolHashrate = src.PoolHashrate,
        NetworkHashrate = src.NetworkHashrate,
        NetworkDifficulty = src.NetworkDifficulty,
        LastNetworkBlockTime = src.LastNetworkBlockTime,
        BlockHeight = src.BlockHeight,
        ConnectedPeers = src.ConnectedPeers,
        SharesPerSecond = src.SharesPerSecond,
        Created = src.Created
    };

    public static PoolStats ToModel(PgEntities.PoolStats src) => new()
    {
        Id = src.Id,
        PoolId = src.PoolId,
        ConnectedMiners = src.ConnectedMiners,
        PoolHashrate = src.PoolHashrate,
        NetworkHashrate = src.NetworkHashrate,
        NetworkDifficulty = src.NetworkDifficulty,
        LastNetworkBlockTime = src.LastNetworkBlockTime,
        BlockHeight = src.BlockHeight,
        ConnectedPeers = src.ConnectedPeers,
        SharesPerSecond = src.SharesPerSecond,
        Created = src.Created
    };

    public static PgEntities.MinerWorkerPerformanceStats ToEntity(MinerWorkerPerformanceStats src) => new()
    {
        PoolId = src.PoolId,
        Miner = src.Miner,
        Worker = src.Worker,
        Hashrate = src.Hashrate,
        SharesPerSecond = src.SharesPerSecond,
        Created = src.Created
    };

    public static MinerWorkerPerformanceStats ToModel(PgEntities.MinerWorkerPerformanceStats src) => new()
    {
        PoolId = src.PoolId,
        Miner = src.Miner,
        Worker = src.Worker,
        Hashrate = src.Hashrate,
        SharesPerSecond = src.SharesPerSecond,
        Created = src.Created
    };

    // Persistence Model / Config -> API Responses

    public static ApiResponses.ApiCoinConfig ToApiCoinConfig(CoinTemplate src) => new()
    {
        Type = src.Symbol,
        Name = src.Name,
        CanonicalName = src.CanonicalName,
        Symbol = src.Symbol,
        Website = src.Website,
        Market = src.Market,
        Family = src.Family.ToString().ToLowerInvariant(),
        Algorithm = src.GetAlgorithmName(),
        Twitter = src.Twitter,
        Discord = src.Discord,
        Telegram = src.Telegram
    };

    public static ApiResponses.ApiPoolPaymentProcessingConfig? ToApiPaymentProcessingConfig(PoolPaymentProcessingConfig? src) => src == null
        ? null
        : new ApiResponses.ApiPoolPaymentProcessingConfig
        {
            Enabled = src.Enabled,
            MinimumPayment = src.MinimumPayment,
            PayoutScheme = src.PayoutScheme.ToString(),
            PayoutSchemeConfig = src.PayoutSchemeConfig,
            Extra = src.Extra
        };

    public static ApiResponses.PoolInfo ToApiPoolInfo(PoolConfig src) => new()
    {
        Id = src.Id,
        Coin = ToApiCoinConfig(src.Template),
        Ports = src.Ports,
        PaymentProcessing = ToApiPaymentProcessingConfig(src.PaymentProcessing),
        ClientConnectionTimeout = src.ClientConnectionTimeout,
        JobRebroadcastTimeout = src.JobRebroadcastTimeout,
        BlockRefreshInterval = src.BlockRefreshInterval,
        Address = src.Address
    };

    public static ApiResponses.AggregatedPoolStats ToApiAggregatedPoolStats(PoolStats src) => new()
    {
        PoolHashrate = src.PoolHashrate,
        ConnectedMiners = src.ConnectedMiners,
        NetworkHashrate = src.NetworkHashrate,
        NetworkDifficulty = src.NetworkDifficulty,
        Created = src.Created
    };

    public static ApiResponses.Block ToApiBlock(Block src) => new()
    {
        PoolId = src.PoolId,
        BlockHeight = src.BlockHeight,
        NetworkDifficulty = src.NetworkDifficulty,
        Status = src.Status.ToString().ToLowerInvariant(),
        Type = src.Type,
        ConfirmationProgress = src.ConfirmationProgress,
        Effort = src.Effort,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Reward = src.Reward,
        Hash = src.Hash,
        Miner = src.Miner,
        Source = src.Source,
        Created = src.Created
    };

    public static ApiResponses.MinerSettings ToApiMinerSettings(MinerSettings src) => new()
    {
        PaymentThreshold = src.PaymentThreshold
    };

    public static MinerSettings ToModel(ApiResponses.MinerSettings src) => new()
    {
        PaymentThreshold = src.PaymentThreshold
    };

    public static ApiResponses.Payment ToApiPayment(Payment src) => new()
    {
        Coin = src.Coin,
        Address = src.Address,
        Amount = src.Amount,
        TransactionConfirmationData = src.TransactionConfirmationData,
        Created = src.Created
    };

    public static ApiResponses.BalanceChange ToApiBalanceChange(BalanceChange src) => new()
    {
        PoolId = src.PoolId,
        Address = src.Address,
        Amount = src.Amount,
        Usage = src.Usage,
        Created = src.Created
    };

    public static ApiResponses.WorkerPerformanceStats ToApiWorkerPerformanceStats(Projections.WorkerPerformanceStats src) => new()
    {
        Hashrate = src.Hashrate,
        SharesPerSecond = src.SharesPerSecond
    };

    public static ApiResponses.WorkerPerformanceStatsContainer? ToApiWorkerPerformanceStatsContainer(Projections.WorkerPerformanceStatsContainer? src) => src == null
        ? null
        : new ApiResponses.WorkerPerformanceStatsContainer
        {
            Created = src.Created,
            Workers = src.Workers?.ToDictionary(kvp => kvp.Key, kvp => ToApiWorkerPerformanceStats(kvp.Value))
        };

    public static ApiResponses.MinerPerformanceStats ToApiMinerPerformanceStats(MinerWorkerPerformanceStats src) => new()
    {
        Miner = src.Miner,
        Hashrate = src.Hashrate,
        SharesPerSecond = src.SharesPerSecond
    };

    public static ApiResponses.MinerStats ToApiMinerStats(Projections.MinerStats src) => new()
    {
        PendingShares = src.PendingShares,
        PendingBalance = src.PendingBalance,
        TotalPaid = src.TotalPaid,
        TodayPaid = src.TodayPaid,
        Performance = ToApiWorkerPerformanceStatsContainer(src.Performance)
    };
}
