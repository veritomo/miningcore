using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.JsonRpc;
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
        var connection = new StratumConnection(logger, clock, ConnectionId, false);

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
            CancellationToken.None,
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(requestString)));
    }

    [Fact]
    public async Task ProcessRequest_Throw_On_Unparseable_Request()
    {
        const string invalidRequestString = "foo bar\n";

        var connection = new StratumConnection(logger, clock, ConnectionId, false);
        var callCount = 0;

        Task handler(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
        {
            callCount++;
            return Task.CompletedTask;
        }

        await Assert.ThrowsAnyAsync<JsonException>(() => connection.ProcessRequestAsync(
            CancellationToken.None,
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(invalidRequestString))));

        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task ProcessRequest_Honor_CancellationToken()
    {
        var connection = new StratumConnection(logger, clock, ConnectionId, false);
        var callCount = 0;

        async Task handler(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
        {
            callCount++;

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<TaskCanceledException>(() => connection.ProcessRequestAsync(
            cts.Token,
            handler,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(requestString))));

        Assert.Equal(1, callCount);
    }
}
