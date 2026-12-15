using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Tests.Util;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinJobTests : TestBase
{
    [Fact]
    public void Process_Valid_Block()
    {
        var (job, worker) = CreateJob(targetHex: "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
        worker.Context.Difficulty = 1e-12;

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

        // validate & process
        var (share, blockHex) = job.ProcessShare(worker, extraNonce2, nTime, nonce);

        Assert.NotNull(share);
        Assert.NotNull(blockHex);
        Assert.Equal(813750, share.BlockHeight);
        Assert.True(share.IsBlockCandidate);

        const string expectedCoinbaseHex =
            "01000000" +
            "01" +
            "0000000000000000000000000000000000000000000000000000000000000000" +
            "ffffffff" +
            "1d" + // scriptSig len (29 bytes)
            "03b66a0c" + // BIP34 height 813750
            "0474574463" + // timestamp
            "08" + // push 8 bytes (ExtraNonce1 || ExtraNonce2)
            "6000000101000000" + // ExtraNonce1 + ExtraNonce2
            "0a4d696e696e67636f7265" + // "Miningcore"
            "feffffff" + // BIP54 nSequence != 0xffffffff
            "01" + // 1 output
            "40be402500000000" + // 6.25 BTC
            "1976a91462e907b15cbf27d5425399ebf6f0fb50ebb88f1888ac" + // P2PKH
            "b56a0c00"; // BIP54 nLockTime = 813749

        var blockBytes = Convert.FromHexString(blockHex!);
        Assert.Equal((byte) 0x01, blockBytes[80]);
        Assert.Equal(expectedCoinbaseHex, Convert.ToHexStringLower(blockBytes.AsSpan(81)));

        Span<byte> expectedMerkle = stackalloc byte[32];
        Sha256D.Digest(Convert.FromHexString(expectedCoinbaseHex), expectedMerkle);
        Assert.Equal(Convert.ToHexStringLower(expectedMerkle), Convert.ToHexStringLower(blockBytes.AsSpan(36, 32)));

        Span<byte> expectedBlockHash = stackalloc byte[32];
        Sha256D.DigestReversed(blockBytes.AsSpan(0, 80), expectedBlockHash);
        Assert.Equal(expectedBlockHash.ToHexString(), share.BlockHash);
    }

    [Fact]
    public void Process_Duplicate_Submission()
    {
        var (job, worker) = CreateJob();
        worker.Context.Difficulty = 1e-12;

        var submitParams = JsonSerializer.Deserialize<string[]>("[\"1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa\",\"00000001\",\"01000000\",\"63445774\",\"0000b4fe\"]", jsonSerializerOptions)!;

        // extract params
        var extraNonce2 = submitParams[2];
        var nTime = submitParams[3];
        var nonce = submitParams[4];

        // validate & process
        var (share, _) = job.ProcessShare(worker, extraNonce2, nTime, nonce);

        Assert.NotNull(share);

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
    public void Process_MinTime_Lower_Bound_Accepted_And_Below_MinTime_Rejected()
    {
        var (job, worker) = CreateJob();
        worker.Context.Difficulty = 1e-12;

        // mintime = 1665422408 (0x63445448) < curtime = 1665423220 (0x63445774)
        var (shareAtMinTime, _) = job.ProcessShare(worker, "01000000", "63445448", "0000b4fe");
        Assert.NotNull(shareAtMinTime);

        // mintime - 1 = 1665422407 (0x63445447) must be rejected
        Assert.ThrowsAny<StratumException>(() => job.ProcessShare(worker, "01000000", "63445447", "0000b4fe"));
    }

    [Fact]
    public void Process_CoinbaseAuxFlags_Included_In_ScriptSig()
    {
        var (job, worker) = CreateJob(
            coinbaseAuxFlags: "062f503253482f",
            targetHex: "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");
        worker.Context.Difficulty = 1e-12;

        var (_, blockHex) = job.ProcessShare(worker, "01000000", "63445774", "0000b4fe");
        Assert.NotNull(blockHex);

        // BIP34 height (03b66a0c) + pushed coinbaseaux flags (07062f503253482f)
        Assert.Contains("03b66a0c07062f503253482f", blockHex!);

        var sampleCoinbase = job.BuildSampleCoinbaseHex();
        Assert.Contains("03b66a0c07062f503253482f", sampleCoinbase);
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

        // BIP141 witness stack (1 item, 32 zero bytes) before BIP54 4-byte locktime (813749 = b56a0c00)
        var witnessStack = coinbaseWitness[^38..^4];
        Assert.Equal((byte) 0x01, witnessStack[0]);
        Assert.Equal((byte) 0x20, witnessStack[1]);
        Assert.All(witnessStack[2..].ToArray(), b => Assert.Equal((byte) 0x00, b));
        Assert.Equal("b56a0c00", Convert.ToHexStringLower(coinbaseWitness[^4..]));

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

    [Fact]
    public void Process_LargeMainnetBlock_SerializesWithoutStackOverflow()
    {
        // Build >2 MB block template with 2,500 synthetic transactions (1024 hex chars = 512 bytes each)
        const int txCount = 2500;
        var dummyTxData = new string('a', 1024);
        var txs = Enumerable.Range(0, txCount)
            .Select(i => new Miningcore.Blockchain.Bitcoin.DaemonResponses.BitcoinBlockTransaction
            {
                TxId = i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture),
                Hash = i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture),
                Data = dummyTxData
            })
            .ToArray();

        var template = new Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate
        {
            Version = 536870912,
            PreviousBlockhash = "00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609",
            CoinbaseValue = 312500000,
            Target = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            MinTime = 1665422408,
            CurTime = 1665423220,
            Bits = "1f00ffff",
            Height = 840000,
            Rules = ["csv", "!segwit"],
            DefaultWitnessCommitment = "6a24aa21a9ede2f61c3f71d1defd3fa999dfa36953755c690689799962b48bebd836974e8cf9",
            Transactions = txs
        };

        var clock = MockMasterClock.FromTicks(638010200200475015);
        var poolAddress = "bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4";
        var scriptPubKey = BitcoinUtils.AddressToScriptPubKey(poolAddress, BitcoinNetwork.Main);
        var worker = new StratumConnection(NullLogger.Instance, clock, "large-block", false);
        worker.SetContext(new BitcoinWorkerContext
        {
            Miner = poolAddress,
            ExtraNonce1 = "60000001",
            Difficulty = 1e-12
        });

        var job = new BitcoinJob();
        job.Init(template, "large1", new PoolConfig(), new ClusterConfig(), clock, scriptPubKey);

        var result = job.ProcessShareForSubmission(worker, "01000000", "63445774", "0000b4fe", null, useSubmitBlockMethod: true);

        Assert.True(result.Share.IsBlockCandidate);
        Assert.NotNull(result.SubmitJsonUtf8);
        Assert.NotNull(result.CoinbaseTxId);
        Assert.True(result.BlockHexLength > txCount * 1024);

        using var doc = JsonDocument.Parse(result.SubmitJsonUtf8!);
        Assert.Equal("submitblock", doc.RootElement.GetProperty("method").GetString());
        var submittedHex = doc.RootElement.GetProperty("params")[0].GetString();
        Assert.NotNull(submittedHex);
        Assert.Equal(result.BlockHexLength, submittedHex!.Length);
        Assert.EndsWith(dummyTxData, submittedHex);
    }

    [Fact]
    public void GetJobParams_And_PreEncodedNotify_AreImmutable()
    {
        var (job, _) = CreateJob();

        var cleanParams = (object[]) job.GetJobParams(true);
        var updateParams = (object[]) job.GetJobParams(false);

        Assert.True((bool) cleanParams[^1]);
        Assert.False((bool) updateParams[^1]);
        Assert.NotSame(cleanParams, updateParams);

        Assert.True(job.NotifyCleanBytes.Span[^1] == (byte) '\n');
        Assert.True(job.NotifyUpdateBytes.Span[^1] == (byte) '\n');

        using var cleanDoc = JsonDocument.Parse(job.NotifyCleanBytes[..^1]);
        using var updateDoc = JsonDocument.Parse(job.NotifyUpdateBytes[..^1]);

        Assert.Equal(BitcoinStratumMethods.MiningNotify, cleanDoc.RootElement.GetProperty("method").GetString());
        Assert.True(cleanDoc.RootElement.GetProperty("params")[8].GetBoolean());
        Assert.False(updateDoc.RootElement.GetProperty("params")[8].GetBoolean());
    }

    private (BitcoinJob, StratumConnection) CreateJob(
        string? defaultWitnessCommitment = null,
        string targetHex = "0000ffff00000000000000000000000000000000000000000000000000000000",
        string poolAddress = "1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa",
        string? coinbaseAuxFlags = null)
    {
        var job = new BitcoinJob();
        var pc = new PoolConfig();

        var witnessJson = defaultWitnessCommitment == null ? "null" : $"\"{defaultWitnessCommitment}\"";
        var flagsJson = coinbaseAuxFlags == null ? "null" : $"\"{coinbaseAuxFlags}\"";
        var blockTemplate = JsonSerializer.Deserialize<Miningcore.Blockchain.Bitcoin.DaemonResponses.BlockTemplate>(
            "{\"version\":536870912,\"previousBlockhash\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609\",\"coinbaseValue\":625000000,\"target\":\"" + targetHex + "\",\"nonceRange\":\"00000000ffffffff\",\"curTime\":1665423220,\"bits\":\"1f00ffff\",\"height\":813750,\"transactions\":[],\"coinbaseAux\":{\"flags\":" + flagsJson + "},\"default_witness_commitment\":" + witnessJson + ",\"capabilities\":[\"proposal\"],\"rules\":[\"csv\",\"!segwit\"],\"vbavailable\":{},\"vbrequired\":0,\"longpollid\":\"00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609814670\",\"mintime\":1665422408,\"mutable\":[\"time\",\"transactions\",\"prevblock\"],\"sigoplimit\":80000,\"sizelimit\":4000000}",
            jsonSerializerOptions)!;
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
