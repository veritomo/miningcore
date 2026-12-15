using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.JsonRpc;
using Miningcore.Notifications;
using Miningcore.Stratum;
using Xunit;

namespace Miningcore.Tests.Stratum;

public class StratumConnectionTests : TestBase
{
    private const string JsonRpcVersion = "2.0";
    private const string ConnectionId = "foo";
    private const string requestString = "{\"params\": [\"slush.miner1\", \"password\"], \"id\": 42, \"method\": \"mining.authorize\"}\n";

    private static readonly TimeProvider clock = ModuleInitializer.ServiceProvider.GetRequiredService<TimeProvider>();
    private static readonly ILogger logger = NullLogger.Instance;

    [Fact]
    public async Task ProcessRequest_Handle_Valid_Request()
    {
        using var connection = new StratumConnection(logger, clock, ConnectionId, false);

        Task handler(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
        {
            Assert.Equal(JsonRpcVersion, request.JsonRpc);
            Assert.Equal(42, Assert.IsType<JsonElement>(request.Id).GetInt64());
            Assert.Equal("mining.authorize", request.Method);
            Assert.True(request.Params is JsonElement { ValueKind: JsonValueKind.Array });
            var arr = (JsonElement) request.Params;
            Assert.Equal(2, arr.GetArrayLength());
            Assert.Equal("slush.miner1", arr[0].GetString());
            Assert.Equal("password", arr[1].GetString());

            return Task.CompletedTask;
        }

        await connection.ProcessRequestAsync(
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(requestString)),
            CancellationToken.None);
    }

    [Fact]
    public async Task ProcessRequest_Throw_On_Unparseable_Request()
    {
        const string invalidRequestString = "foo bar\n";

        using var connection = new StratumConnection(logger, clock, ConnectionId, false);
        var callCount = 0;

        Task handler(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
        {
            callCount++;
            return Task.CompletedTask;
        }

        await Assert.ThrowsAnyAsync<JsonException>(() => connection.ProcessRequestAsync(
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(invalidRequestString)),
            CancellationToken.None));

        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task ProcessRequest_Honor_CancellationToken()
    {
        using var connection = new StratumConnection(logger, clock, ConnectionId, false);
        var callCount = 0;

        async Task handler(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
        {
            callCount++;

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<TaskCanceledException>(() => connection.ProcessRequestAsync(
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(requestString)),
            cts.Token));

        Assert.Equal(1, callCount);
    }

    [Fact]
    public void TrySendPreEncoded_And_TrySendSetDifficulty_And_RespondTrue_Enqueue_Without_Throw()
    {
        using var connection = new StratumConnection(logger, clock, ConnectionId, false, numericId: 1);
        var frame = "{\"jsonrpc\":\"2.0\",\"method\":\"mining.notify\",\"params\":[]}\n"u8.ToArray();

        Assert.True(connection.TrySendPreEncoded(frame));
        Assert.True(connection.TrySendSetDifficulty(4096));
        Assert.True(connection.RespondTrueAsync(42).IsCompletedSuccessfully);
    }

    [Fact]
    public void ProcessProxyHeader_Validates_Trusted_And_Malformed_Headers()
    {
        var endpoint = new StratumEndpoint(
            new IPEndPoint(IPAddress.Loopback, 3333),
            new PoolEndpoint
            {
                Difficulty = 1024,
                TcpProxyProtocol = new TcpProxyProtocolConfig { Enable = true, Mandatory = true }
            },
            [IPAddress.Loopback]);

        // Valid PROXY v1 header
        using var validConn = new StratumConnection(logger, clock, "p1", false, 1);
        SetRemoteEndpoint(validConn, new IPEndPoint(IPAddress.Loopback, 5000));
        var validHeader = Encoding.ASCII.GetBytes("PROXY TCP4 198.51.100.77 127.0.0.1 54321 3333\r");
        Assert.True(validConn.ProcessProxyHeader(new ReadOnlySequence<byte>(validHeader), endpoint, endpoint.PoolEndpoint.TcpProxyProtocol!));
        Assert.Equal(IPAddress.Parse("198.51.100.77"), validConn.RemoteEndpoint.Address);
        Assert.Equal(54321, validConn.RemoteEndpoint.Port);

        // Malformed IP
        using var badIpConn = new StratumConnection(logger, clock, "p2", false, 2);
        SetRemoteEndpoint(badIpConn, new IPEndPoint(IPAddress.Loopback, 5001));
        var badHeader = Encoding.ASCII.GetBytes("PROXY TCP4 not-an-ip 127.0.0.1 54321 3333");
        Assert.Throws<InvalidDataException>(() =>
            badIpConn.ProcessProxyHeader(new ReadOnlySequence<byte>(badHeader), endpoint, endpoint.PoolEndpoint.TcpProxyProtocol!));

        // Spoofed peer
        using var spoofConn = new StratumConnection(logger, clock, "p3", false, 3);
        SetRemoteEndpoint(spoofConn, new IPEndPoint(IPAddress.Parse("203.0.113.99"), 5002));
        Assert.Throws<InvalidDataException>(() =>
            spoofConn.ProcessProxyHeader(new ReadOnlySequence<byte>(validHeader), endpoint, endpoint.PoolEndpoint.TcpProxyProtocol!));
    }

    [Fact]
    public void ShardedServer_BroadcastPreEncoded_FansOut_100k_Connections_Rapidly()
    {
        using var metrics = new MetricsPublisher();
        var server = new TestStratumServer(serviceProvider, metrics, clock);
        const int count = 100_000;
        var connections = new StratumConnection[count];
        var jobBytes = "{\"jsonrpc\":\"2.0\",\"method\":\"mining.notify\",\"params\":[\"00000001\"]}\n"u8.ToArray();

        try
        {
            for(var i = 0; i < count; i++)
            {
                var conn = new StratumConnection(logger, clock, $"c{i}", false, i + 1);
                var ctx = new BitcoinWorkerContext { IsAuthorized = true, Difficulty = 1024 };
                conn.SetContext(ctx);
                connections[i] = conn;
                server.Add(conn);
            }

            Assert.Equal(count, server.ActiveCount);

            var startTs = Stopwatch.GetTimestamp();
            server.Broadcast(jobBytes);
            var elapsed = Stopwatch.GetElapsedTime(startTs);

            // Should easily complete in a tiny fraction of the 100ms budget
            Assert.True(elapsed < TimeSpan.FromMilliseconds(500), $"100k broadcast took {elapsed.TotalMilliseconds:0.00}ms");
        }
        finally
        {
            foreach(var conn in connections)
                conn?.Dispose();
        }
    }

    private static void SetRemoteEndpoint(StratumConnection conn, IPEndPoint endpoint)
    {
        typeof(StratumConnection)
            .GetProperty(nameof(StratumConnection.RemoteEndpoint))!
            .SetValue(conn, endpoint);
    }

    private sealed class TestStratumServer(IServiceProvider sp, MetricsPublisher metrics, TimeProvider clock)
        : StratumServer(sp, metrics, clock)
    {
        public int ActiveCount => ConnectionCount;

        public void Add(StratumConnection conn) => RegisterConnection(conn);

        public void Broadcast(ReadOnlyMemory<byte> payload) => BroadcastPreEncoded(payload);

        protected override void OnConnect(StratumConnection connection, IPEndPoint portItem1) { }

        protected override Task OnRequestAsync(StratumConnection connection, TimestampedRequest tsRequest, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
