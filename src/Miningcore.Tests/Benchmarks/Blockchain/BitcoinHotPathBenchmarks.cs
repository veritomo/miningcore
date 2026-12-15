using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.Blockchain;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Crypto;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Stratum;
using Miningcore.Tests.Util;

namespace Miningcore.Tests.Benchmarks.Blockchain;

[MemoryDiagnoser]
public sealed class BitcoinHotPathBenchmarks : TestBase, IDisposable
{
    private readonly byte[] header = new byte[80];
    private readonly byte[] hashOut = new byte[32];
    private readonly byte[] coinbaseHash = new byte[32];
    private MerkleTree merkleTree = null!;
    private BitcoinJob job = null!;
    private StratumConnection worker = null!;
    private uint nonceCounter;

    [GlobalSetup]
    public void Setup()
    {
        ModuleInitializer.Initialize();

        RandomNumberGenerator.Fill(header);
        RandomNumberGenerator.Fill(coinbaseHash);

        var txHashes = Enumerable.Range(0, 512)
            .Select(_ => RandomNumberGenerator.GetBytes(32))
            .ToArray();
        merkleTree = new MerkleTree(txHashes);

        var template = JsonSerializer.Deserialize<BlockTemplate>(
            "{\"version\":536870912,\"previousBlockhash\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609\",\"coinbaseValue\":312500000,\"target\":\"00000000000000000003a4b5c6d7e8f90123456789abcdef0123456789abcdef\",\"nonceRange\":\"00000000ffffffff\",\"curTime\":1665423220,\"bits\":\"1f00ffff\",\"height\":840000,\"transactions\":[],\"coinbaseAux\":{\"flags\":null},\"default_witness_commitment\":null,\"capabilities\":[\"proposal\"],\"rules\":[\"csv\",\"!segwit\"],\"vbavailable\":{},\"vbrequired\":0,\"longpollid\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609814670\",\"mintime\":1665422408,\"mutable\":[\"time\",\"transactions\",\"prevblock\"],\"sigoplimit\":80000,\"sizelimit\":4000000}",
            jsonSerializerOptions)!;

        var clock = MockMasterClock.FromTicks(638010200200475015);
        var scriptPubKey = BitcoinUtils.AddressToScriptPubKey("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BitcoinNetwork.Main);

        var context = new BitcoinWorkerContext
        {
            Miner = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4",
            ExtraNonce1 = "60000001",
            Difficulty = 1e-12,
            UserAgent = "benchmark/1.0"
        };

        worker = new StratumConnection(NullLogger.Instance, clock, "bench", false);
        worker.SetContext(context);

        job = new BitcoinJob();
        job.Init(template, "1", new PoolConfig(), new ClusterConfig(), clock, scriptPubKey);
    }

    [GlobalCleanup]
    public void Dispose()
    {
        worker?.Dispose();
    }

    [Benchmark]
    public void Sha256D_Header80Bytes()
    {
        Sha256D.Digest(header, hashOut);
    }

    [Benchmark]
    public void MerkleTree_WithFirst()
    {
        merkleTree.WithFirst(coinbaseHash, hashOut);
    }

    [Benchmark]
    public double LittleEndianBytes32ToDouble_Diff()
    {
        return BitcoinConstants.Diff1Double / BitcoinUtils.LittleEndianBytes32ToDouble(hashOut);
    }

    [Benchmark]
    public (Share Share, string? BlockHex) BitcoinJob_ProcessShare()
    {
        var nonce = unchecked(nonceCounter++).ToString("x8", CultureInfo.InvariantCulture);
        return job.ProcessShare(worker, "01000000", "63445774", nonce);
    }
}
