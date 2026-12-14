using System;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Xunit;
#pragma warning disable 8974

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinJobTests : TestBase
{
    [Fact]
    public void Process_Valid_Block()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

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

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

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

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"00000000\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

        // validate & process
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, nTime, nonce));
    }

    [Fact]
    public void Process_Invalid_Time()
    {
        var (job, worker) = CreateJob();

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"13445774\",\"0000b4fe\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

        // validate & process
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, nTime, nonce));
    }

    [Fact]
    public void Process_Segwit_Block_Includes_BIP141_Witness_Coinbase()
    {
        var (job, worker) = CreateJob(
            defaultWitnessCommitment: "6a24aa21a9ede2f61c3f71d1defd3fa999dfa36953755c690689799962b48bebd836974e8cf9",
            targetHex: "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            poolAddress: "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4");
        worker.Context.Difficulty = 1e-12;

        var (share, blockHex) = job.ProcessShare(worker, "01000000", "63445774", "0000b4fe");

        Assert.True(share.IsBlockCandidate);
        Assert.NotNull(blockHex);

        var blockBytes = Convert.FromHexString(blockHex!);
        var header = blockBytes.AsSpan(0, 80);
        Assert.Equal((byte) 0x01, blockBytes[80]); // 1 transaction

        var coinbaseWitness = blockBytes.AsSpan(81);
        // BIP141 marker/flag right after 4-byte coinbase version
        Assert.Equal("01000000", Convert.ToHexStringLower(coinbaseWitness[..4]));
        Assert.Equal((byte) 0x00, coinbaseWitness[4]);
        Assert.Equal((byte) 0x01, coinbaseWitness[5]);

        // BIP141 witness stack (1 item, 32 zero bytes) before 4-byte locktime
        var witnessStack = coinbaseWitness[^38..^4];
        Assert.Equal((byte) 0x01, witnessStack[0]);
        Assert.Equal((byte) 0x20, witnessStack[1]);
        Assert.All(witnessStack[2..].ToArray(), b => Assert.Equal((byte) 0x00, b));
        Assert.Equal("00000000", Convert.ToHexStringLower(coinbaseWitness[^4..]));

        // Header Merkle root (0 additional txns) must match SHA256d of non-witness coinbase txid
        var middleLen = coinbaseWitness.Length - 6 - 38;
        var coinbaseNonWitness = new byte[4 + middleLen + 4];
        coinbaseWitness[..4].CopyTo(coinbaseNonWitness);
        coinbaseWitness.Slice(6, middleLen).CopyTo(coinbaseNonWitness.AsSpan(4));
        coinbaseWitness[^4..].CopyTo(coinbaseNonWitness.AsSpan(4 + middleLen));

        Span<byte> coinbaseTxid = stackalloc byte[32];
        Sha256D.Digest(coinbaseNonWitness, coinbaseTxid);
        Assert.Equal(Convert.ToHexStringLower(coinbaseTxid), Convert.ToHexStringLower(header.Slice(36, 32)));

        Span<byte> expectedBlockHash = stackalloc byte[32];
        Sha256D.DigestReversed(header, expectedBlockHash);
        Assert.Equal(expectedBlockHash.ToHexString(), share.BlockHash);
    }

    [Fact]
    public void Process_VersionRolling_Allows_Different_VersionBits_On_Same_Nonce()
    {
        var (job, worker) = CreateJob();
        worker.Context.VersionRollingMask = BitcoinConstants.VersionRollingPoolMask;
        worker.Context.Difficulty = 1e-12;

        var (share1, _) = job.ProcessShare(worker, "01000000", "63445774", "0000b4fe", "00000000");
        var (share2, _) = job.ProcessShare(worker, "01000000", "63445774", "0000b4fe", "00002000");

        Assert.NotNull(share1);
        Assert.NotNull(share2);
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, "01000000", "63445774", "0000b4fe", "00002000"));
    }

    [Theory]
    [InlineData("0100")]
    [InlineData("0100000000")]
    [InlineData("zzzzzzzz")]
    public void Process_Invalid_ExtraNonce2_Throws(string extraNonce2)
    {
        var (job, worker) = CreateJob();
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, extraNonce2, "63445774", "0000b4fe"));
    }

    private (BitcoinJob, StratumConnection) CreateJob(
        string? defaultWitnessCommitment = null,
        string targetHex = "0000ffff00000000000000000000000000000000000000000000000000000000",
        string poolAddress = "1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa")
    {
        var job = new BitcoinJob();
        var pc = new PoolConfig();

        var witnessJson = defaultWitnessCommitment == null ? "null" : $"\"{defaultWitnessCommitment}\"";
        var blockTemplate = JsonSerializer.Deserialize<Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate>(
            "{\"version\":536870912,\"previousBlockhash\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609\",\"coinbaseValue\":625000000,\"target\":\"" + targetHex + "\",\"nonceRange\":\"00000000ffffffff\",\"curTime\":1665423220,\"bits\":\"1f00ffff\",\"height\":813750,\"transactions\":[],\"coinbaseAux\":{\"flags\":null},\"default_witness_commitment\":" + witnessJson + ",\"capabilities\":[\"proposal\"],\"rules\":[\"csv\",\"segwit\"],\"vbavailable\":{},\"vbrequired\":0,\"longpollid\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609814670\",\"mintime\":1665422408,\"mutable\":[\"time\",\"transactions\",\"prevblock\"],\"sigoplimit\":80000,\"sizelimit\":4000000}",
            jsonSerializerOptions);
        var clock = MockMasterClock.FromTicks(638010200200475015);
        var poolScriptPubKey = BitcoinUtils.AddressToScriptPubKey(poolAddress, BitcoinNetwork.Main);

        var context = new BitcoinWorkerContext
        {
            Miner = poolAddress,
            ExtraNonce1 = "60000001",
            Difficulty = 0.01,
            UserAgent = "cpuminer-multi/1.3.1"
        };

        var worker = new StratumConnection(NullLogger.Instance, clock, "1", false);
        worker.SetContext(context);

        job.Init(blockTemplate, "1", pc, new ClusterConfig(), clock, poolScriptPubKey);

        return (job, worker);
    }
}
