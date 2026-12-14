using System.Text.Json;
using Miningcore.Blockchain;
using Miningcore.Configuration;
using Miningcore.Mining;

namespace Miningcore.Api.Responses;

public class ApiCoinConfig
{
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Symbol { get; set; }
    public string? Algorithm { get; set; }
}

public class ApiPoolPaymentProcessingConfig
{
    public bool Enabled { get; set; }
    public decimal MinimumPayment { get; set; } // in pool-base-currency (ie. Bitcoin, not Satoshis)
    public string? PayoutScheme { get; set; }
    public JsonElement? PayoutSchemeConfig { get; set; }
}

public partial class PoolInfo
{
    // Configuration Properties directly mapping to PoolConfig (omitting security relevant fields)
    public string Id { get; set; } = string.Empty;

    public ApiCoinConfig Coin { get; set; } = new();
    public Dictionary<int, PoolEndpoint> Ports { get; set; } = new();
    public ApiPoolPaymentProcessingConfig? PaymentProcessing { get; set; }
    public PoolShareBasedBanningConfig? ShareBasedBanning { get; set; }
    public int ClientConnectionTimeout { get; set; }
    public int JobRebroadcastTimeout { get; set; }
    public int BlockRefreshInterval { get; set; }
    public float PoolFeePercent { get; set; }
    public string Address { get; set; } = string.Empty;
    public string? AddressInfoLink { get; set; }

    // Stats
    public PoolStats? PoolStats { get; set; }

    public BlockchainStats? NetworkStats { get; set; }
    public MinerPerformanceStats[]? TopMiners { get; set; }
    public decimal TotalPaid { get; set; }
    public uint TotalBlocks { get; set; }
    public DateTime? LastPoolBlockTime { get; set; }
    public double PoolEffort { get; set; }
}

public class GetPoolsResponse
{
    public PoolInfo[] Pools { get; set; } = [];
}
