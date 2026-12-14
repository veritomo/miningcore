using System.Buffers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.JsonRpc;
using Miningcore.Stratum;

namespace Miningcore.Tests.Benchmarks.Stratum;

[MemoryDiagnoser]
public class StratumConnectionBenchmarks : TestBase
{
    private const string ConnectionId = "foo";
    private const string requestString = "{\"params\": [\"slush.miner1\", \"password\"], \"id\": 42, \"method\": \"mining.authorize\"}\n";

    private TimeProvider clock = null!;
    private ILogger logger = null!;
    private StratumConnection connection = null!;

    [GlobalSetup]
    public void Setup()
    {
        ModuleInitializer.Initialize();

        clock = ModuleInitializer.ServiceProvider.GetRequiredService<TimeProvider>();
        logger = NullLogger.Instance;

        connection = new(logger, clock, ConnectionId, false);
    }

    private static Task OnPlaceholderRequestAsync(StratumConnection con, JsonRpcRequest request, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    [Benchmark]
    public async Task ProcessRequest_Handle_Valid_Request()
    {
        await connection.ProcessRequestAsync(
            CancellationToken.None,
            OnPlaceholderRequestAsync,
            new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(requestString)));
    }
}
