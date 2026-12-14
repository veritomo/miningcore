using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Miningcore.Blockchain.Bitcoin;
// ReSharper disable UnusedAutoPropertyAccessor.Global
// ReSharper disable PropertyCanBeMadeInitOnly.Global
// ReSharper disable ClassNeverInstantiated.Global
// ReSharper disable InconsistentNaming

namespace Miningcore.Configuration;

public enum PayoutScheme
{
    PPLNS = 1,
    PPSPlus = 2,
}

public partial class ClusterLoggingConfig
{
    public string Level { get; set; }
    public bool EnableConsoleLog { get; set; }
    public bool EnableConsoleColors { get; set; }
    public bool GPDRCompliant { get; set; }
}

public partial class NetworkEndpointConfig
{
    public string Host { get; set; }
    public int Port { get; set; }
}

public partial class AuthenticatedNetworkEndpointConfig : NetworkEndpointConfig
{
    public string User { get; set; }
    public string Password { get; set; }
}

public class DaemonEndpointConfig : AuthenticatedNetworkEndpointConfig
{
    /// <summary>
    /// Use SSL to for RPC requests
    /// </summary>
    public bool Ssl { get; set; }

    /// <summary>
    /// Use HTTP2 protocol for RPC requests (don't use this unless your daemon(s) live behind a HTTP reverse proxy)
    /// </summary>
    public bool Http2 { get; set; }

    /// <summary>
    /// Optional endpoint category
    /// </summary>
    public string Category { get; set; }

    /// <summary>
    /// Optional request path for RPC requests
    /// </summary>
    public string HttpPath { get; set; }
}

public class DatabaseConfig : AuthenticatedNetworkEndpointConfig
{
    public string Database { get; set; }
}

public class PostgresConfig : DatabaseConfig
{
    /// <summary>
    /// Enable Transport layer security (TLS)
    /// </summary>
    public bool Tls { get; set; }

    /// <summary>
    /// Location of a client certificate to be sent to the server (.PFX or .PEM)
    /// </summary>
    public string TlsCert { get; set; }

    /// <summary>
    /// Location of a client certificate private key to be sent to the server
    /// </summary>
    public string TlsKey { get; set; }

    /// <summary>
    /// Client certificate password
    /// </summary>
    public string TlsPassword { get; set; }

    /// <summary>
    /// Trust (self-signed) server certificate
    /// </summary>
    public bool TlsNoValidate { get; set; }

    public int? CommandTimeout { get; set; }
}

public class TcpProxyProtocolConfig
{
    /// <summary>
    /// Enable for client IP addresses to be detected when using a load balancer with TCP proxy protocol enabled, such as HAProxy.
    /// </summary>
    public bool Enable { get; set; }

    /// <summary>
    /// Terminate connections that are not beginning with a proxy-protocol header
    /// </summary>
    public bool Mandatory { get; set; }

    /// <summary>
    /// List of IP addresses of valid proxy addresses. If absent, localhost is used
    /// </summary>
    public string[] ProxyAddresses { get; set; }
}

public partial class PoolEndpoint
{
    public string ListenAddress { get; set; }
    public string Name { get; set; }
    public double Difficulty { get; set; }
    public TcpProxyProtocolConfig TcpProxyProtocol { get; set; }
    public VarDiffConfig VarDiff { get; set; }

    /// <summary>
    /// Enable Transport layer security (TLS)
    /// If set to true, you must specify values for either TlsPemFile or TlsPfxFile
    /// If TlsPemFile does not include the private key, TlsKeyFile is also required
    /// </summary>
    public bool Tls { get; set; }

    /// <summary>
    /// Enable TLS sniffing
    /// Check incoming stratum connections for TLS handshake indicator and default to non-TLS if not present
    /// </summary>
    public bool TlsAuto { get; set; }

    /// <summary>
    /// PKCS certificate file
    /// </summary>
    public string TlsPfxFile { get; set; }

    /// <summary>
    /// Certificate file password
    /// </summary>
    public string TlsPfxPassword { get; set; }
}

public partial class VarDiffConfig
{
    /// <summary>
    /// Minimum difficulty
    /// </summary>
    public double MinDiff { get; set; }

    /// <summary>
    /// Network difficulty will be used if it is lower than this
    /// </summary>
    public double? MaxDiff { get; set; }

    /// <summary>
    /// Do not alter difficulty by more than this during a single retarget in either direction
    /// </summary>
    public double? MaxDelta { get; set; }

    /// <summary>
    /// Try to get 1 share per this many seconds
    /// </summary>
    public double TargetTime { get; set; }

    /// <summary>
    /// Check to see if we should retarget every this many seconds
    /// </summary>
    public double RetargetTime { get; set; }

    /// <summary>
    /// Allow submission frequency to diverge this much (%) from target time without triggering a retarget
    /// </summary>
    public double VariancePercent { get; set; }
}

public class ClusterBanningConfig
{
    /// <summary>
    /// Ban clients sending non-json or invalid json
    /// </summary>
    public bool? BanOnJunkReceive { get; set; }

    /// <summary>
    /// Ban miners for crossing invalid share threshold
    /// </summary>
    public bool? BanOnInvalidShares { get; set; }

    /// <summary>
    /// Ban clients sending invalid logins
    /// </summary>
    public bool? BanOnLoginFailure { get; set; }
}

public partial class PoolShareBasedBanningConfig
{
    public bool Enabled { get; set; }
    public int CheckThreshold { get; set; } // Check stats when this many shares have been submitted
    public double InvalidPercent { get; set; } // What percent of invalid shares triggers ban
    public int Time { get; set; } // How many seconds to ban worker for
}

public partial class PoolPaymentProcessingConfig
{
    public bool Enabled { get; set; }
    public decimal MinimumPayment { get; set; } // in pool-base-currency (ie. Bitcoin, not Satoshis)
    public PayoutScheme PayoutScheme { get; set; }
    public JsonElement? PayoutSchemeConfig { get; set; }

    /// <summary>
    /// Wallet Password if the daemon is running with an encrypted wallet (used for unlocking wallet during payment processing)
    /// </summary>
    public string WalletPassword { get; set; }

    /// <summary>
    /// If true, miners pay payment tx fees
    /// </summary>
    public bool MinersPayTxFees { get; set; }
}

public partial class ClusterPaymentProcessingConfig
{
    public bool Enabled { get; set; }
    public int Interval { get; set; }

    /// <summary>
    /// Indentifier used in coinbase transactions to identify the pool
    /// </summary>
    public string CoinbaseString  { get; set; }
}

public partial class PersistenceConfig
{
    public PostgresConfig Postgres { get; set; }
}

public class RewardRecipient
{
    public string Address { get; set; }
    public decimal Percentage { get; set; }

    /// <summary>
    /// Optional recipient type
    /// </summary>
    public string Type { get; set; }
}

public class ApiTlsConfig
{
    public bool Enabled { get; set; }
    public string TlsPfxFile { get; set; }
    public string TlsPfxPassword { get; set; }
}


public partial class ApiConfig
{
    public bool Enabled { get; set; }
    public string ListenAddress { get; set; }
    public int Port { get; set; }

    public ApiTlsConfig Tls { get; set; }

    /// <summary>
    /// Port for admin-apis
    /// </summary>
    public int? AdminPort { get; set; }

    /// <summary>
    /// Port for prometheus compatible metrics endpoint /metrics
    /// </summary>
    public int? MetricsPort { get; set; }

    /// <summary>
    /// Restricts access to the admin API to these IP addresses
    /// If this list null or empty, the default is 127.0.0.1
    /// </summary>
    public string[] AdminIpWhitelist { get; set; }

    /// <summary>
    /// Restricts access to the /metrics endpoint to these IP addresses
    /// If this list null or empty, the default is 127.0.0.1
    /// </summary>
    public string[] MetricsIpWhitelist { get; set; }

    /// <summary>
    /// Optional fixed-window API rate limiting configuration
    /// </summary>
    public ApiRateLimitingConfig? RateLimiting { get; set; }
}

public class ApiRateLimitingConfig
{
    public bool Enabled { get; set; } = true;
    public int PermitLimit { get; set; } = 120;
    public int WindowSeconds { get; set; } = 60;
}

public class Statistics
{
    /// <summary>
    /// Statistics update interval in seconds
    /// </summary>
    public int? UpdateInterval { get; set; }

    /// <summary>
    /// Time window of shares to take into account when calculating - in minutes
    /// </summary>
    public int? HashrateCalculationWindow { get; set; }

    /// <summary>
    /// Stats cleanup interval in hours
    /// </summary>
    public int? GcInterval { get; set; }

    /// <summary>
    /// Time window in days of stats to discard when cleaning up periodically
    /// </summary>
    public int? CleanupDays { get; set; }

}

public class ClusterMemoryConfig
{
    /// <summary>
    /// RecyclableMemoryStream MaximumFreeSmallPoolBytes
    /// WARNING: Don't use this if you don't know what you are doing
    /// </summary>
    public int? RmsmMaximumFreeSmallPoolBytes { get; set; }

    /// <summary>
    /// RecyclableMemoryStream MaximumFreeLargePoolBytes
    /// WARNING: Don't use this if you don't know what you are doing
    /// </summary>
    public int? RmsmMaximumFreeLargePoolBytes { get; set; }
}

public partial class PoolConfig
{
    /// <summary>
    /// unique id
    /// </summary>
    [Required]
    public string Id { get; set; }

    public bool Enabled { get; set; }

    [Required]
    public Dictionary<int, PoolEndpoint> Ports { get; set; }

    [Required]
    public DaemonEndpointConfig[] Daemons { get; set; }

    public PoolPaymentProcessingConfig PaymentProcessing { get; set; }
    public PoolShareBasedBanningConfig Banning { get; set; }
    public RewardRecipient[] RewardRecipients { get; set; }
    public string Address { get; set; }
    public BitcoinAddressType AddressType { get; set; } = BitcoinAddressType.Legacy;
    public int? MaxActiveJobs { get; set; }
    public JsonElement? GBTArgs { get; set; }
    public int? MinimumConfirmations { get; set; }
    public int ClientConnectionTimeout { get; set; }
    public int JobRebroadcastTimeout { get; set; }
    public int BlockRefreshInterval { get; set; }

    /// <summary>
    /// Interval in seconds for performing sweeps over connected miners operating on a too high diff to submit shares and adjust varDiff down
    /// </summary>
    public int? VardiffIdleSweepInterval { get; set; }
}

public partial class ClusterConfig
{
    /// <summary>
    /// cluster instance id (only used in clustering setups)
    /// </summary>
    public byte? InstanceId { get; set; }

    public string ClusterName { get; set; }
    public ClusterLoggingConfig Logging { get; set; }
    public ClusterBanningConfig Banning { get; set; }
    public PersistenceConfig Persistence { get; set; }
    public ClusterPaymentProcessingConfig PaymentProcessing { get; set; }
    public ApiConfig Api { get; set; }
    public Statistics Statistics { get; set; }
    public ClusterMemoryConfig Memory { get; set; }

    public string ShareRecoveryFile { get; set; }

    [Required]
    public PoolConfig[] Pools { get; set; }
}
