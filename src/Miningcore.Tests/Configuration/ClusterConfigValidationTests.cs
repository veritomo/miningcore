using Miningcore.Configuration;
using Xunit;

namespace Miningcore.Tests.Configuration;

public class ClusterConfigValidationTests
{
    private static ClusterConfig CreateValidConfig() => new()
    {
        PaymentProcessing = new ClusterPaymentProcessingConfig { Enabled = false },
        Api = new ApiConfig { Enabled = true, ListenAddress = "127.0.0.1", Port = 4000 },
        Pool = new PoolConfig
        {
            Address = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4",
            Ports = new Dictionary<int, PoolEndpoint>
            {
                [3333] = new PoolEndpoint { Difficulty = 1024 }
            },
            Daemons =
            [
                new DaemonEndpointConfig { Host = "127.0.0.1", Port = 8332 }
            ]
        }
    };

    [Fact]
    public void Validate_ValidConfig_Succeeds()
    {
        var config = CreateValidConfig();
        config.Validate();
    }

    [Fact]
    public void Validate_Rejects_Invalid_Api_Ports_And_Whitelists()
    {
        var config = CreateValidConfig();
        config.Api!.ListenAddress = "not-an-ip";
        config.Api.Port = 70000;
        config.Api.AdminIpWhitelist = ["bad-ip"];
        config.Api.MetricsIpWhitelist = [""];

        var ex = Assert.Throws<ConfigValidationException>(() => config.Validate());
        Assert.Contains(ex.Errors, e => e.Contains("listenAddress", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("API: Invalid port", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("adminIpWhitelist", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("metricsIpWhitelist", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_Rejects_OutOfRange_StratumPort_Excessive_Fee_And_NonPositive_MinPayment()
    {
        var config = CreateValidConfig();
        config.Pool.Ports[0] = new PoolEndpoint { Difficulty = 1024 };
        config.Pool.Ports[70000] = new PoolEndpoint { Difficulty = 1024 };
        config.Pool.RewardRecipients =
        [
            new RewardRecipient { Address = "bc1qa", Percentage = 60 },
            new RewardRecipient { Address = "bc1qb", Percentage = 50 }
        ];
        config.Pool.PaymentProcessing = new PoolPaymentProcessingConfig
        {
            Enabled = true,
            MinimumPayment = 0
        };

        var ex = Assert.Throws<ConfigValidationException>(() => config.Validate());
        Assert.Contains(ex.Errors, e => e.Contains("stratum port number 0", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("stratum port number 70000", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("exceeds 100%", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, e => e.Contains("minimumPayment", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildPostgresConnectionString_Safely_Handles_Special_Password_Characters()
    {
        var pg = new PostgresConfig
        {
            Host = "db.internal",
            Port = 5432,
            Database = "miningcore",
            User = "pool_user",
            Password = "p@ss;word='123\"!",
            Tls = true,
            TlsNoValidate = false
        };

        var cs = Program.BuildPostgresConnectionString(pg);
        var parsed = new Npgsql.NpgsqlConnectionStringBuilder(cs);

        Assert.Equal("db.internal", parsed.Host);
        Assert.Equal(5432, parsed.Port);
        Assert.Equal("miningcore", parsed.Database);
        Assert.Equal("pool_user", parsed.Username);
        Assert.Equal("p@ss;word='123\"!", parsed.Password);
        Assert.Equal(Npgsql.SslMode.VerifyFull, parsed.SslMode);
    }
}
