using Microsoft.Extensions.DependencyInjection;
using Microsoft.IO;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using NBitcoin;
using Newtonsoft.Json;
using NLog;
using Xunit;
#pragma warning disable 8974

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinJobTests : TestBase
{
    [Fact]
    public void Process_Valid_Block()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonConvert.DeserializeObject<object[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerSettings);

        // extract params
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;

        // validate & process
        var (share, blockHex) = job.ProcessShare(worker, extraNonce2, nTime, nonce);

        Assert.NotNull(share);
        Assert.Equal("00008b3908b6899b893d09a03a4323691b7ad419b9d9bdf8b32d8a1c48f851ac", share.BlockHash);
        Assert.Equal("000000200936ada1864b0e40a0b523ec3d00fc1a7cee084165a1010000000000000000003673d4ae66222af8f30b20fa89e902ae212fe759495e94a87758c181f67c563074574463ffff001ffeb400000101000000010000000000000000000000000000000000000000000000000000000000000000ffffffff1d03b66a0c04745744630060000001010000000a4d696e696e67636f7265000000000140be4025000000001976a91462e907b15cbf27d5425399ebf6f0fb50ebb88f1888ac00000000", blockHex);
        Assert.Equal(813750, share.BlockHeight);
        Assert.True(share.IsBlockCandidate);
    }

    [Fact]
    public void Process_Duplicate_Submission()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonConvert.DeserializeObject<object[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerSettings);

        // extract params
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;

        // validate & process
        var (share, _) = job.ProcessShare(worker, extraNonce2, nTime, nonce);

        Assert.NotNull(share);
        Assert.True(share.IsBlockCandidate);

        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, nTime, nonce));
    }

    [Fact]
    public void Process_Invalid_Nonce()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonConvert.DeserializeObject<object[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"00000000\"]", jsonSerializerSettings);

        // extract params
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;

        // validate & process
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, nTime, nonce));
    }

    [Fact]
    public void Process_Invalid_Time()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonConvert.DeserializeObject<object[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"13445774\",\"0000b4fe\"]", jsonSerializerSettings);

        // extract params
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;

        // validate & process
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, nTime, nonce));
    }

    private (BitcoinJob, StratumConnection) CreateJob()
    {
        var job = new BitcoinJob();
        var coin = (BitcoinTemplate) ModuleInitializer.CoinTemplates["bitcoin"];
        var pc = new PoolConfig { Template = coin };

        var blockTemplate = JsonConvert.DeserializeObject<Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate>("{\"version\":536870912,\"previousBlockhash\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609\",\"coinbaseValue\":625000000,\"target\":\"0000ffff00000000000000000000000000000000000000000000000000000000\",\"nonceRange\":\"00000000ffffffff\",\"curTime\":1665423220,\"bits\":\"1f00ffff\",\"height\":813750,\"transactions\":[],\"coinbaseAux\":{\"flags\":null},\"default_witness_commitment\":null,\"capabilities\":[\"proposal\"],\"rules\":[\"csv\",\"segwit\"],\"vbavailable\":{},\"vbrequired\":0,\"longpollid\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609814670\",\"mintime\":1665422408,\"mutable\":[\"time\",\"transactions\",\"prevblock\"],\"sigoplimit\":80000,\"sizelimit\":4000000}", jsonSerializerSettings);
        var clock = MockMasterClock.FromTicks(638010200200475015);
        var poolAddressDestination = BitcoinUtils.AddressToDestination("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", Network.Main);
        var network = Network.Main;

        var context = new BitcoinWorkerContext
        {
            Miner = "1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa",
            ExtraNonce1 = "60000001",
            Difficulty = 0.01,
            UserAgent = "cpuminer-multi/1.3.1"
        };

        var worker = new StratumConnection(new NullLogger(LogManager.LogFactory), serviceProvider.GetRequiredService<RecyclableMemoryStreamManager>(), clock, "1", false);
        worker.SetContext(context);

        job.Init(blockTemplate, "1", pc, null, new ClusterConfig(), clock, poolAddressDestination, network, false,
            coin.ShareMultiplier, coin.CoinbaseHasherValue, coin.HeaderHasherValue, coin.BlockHasherValue);

        return (job, worker);
    }
}
