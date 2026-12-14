using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Crypto;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Miningcore.Util;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJob
{
    protected TimeProvider clock = null!;
    protected int extraNoncePlaceHolderLength;

    protected byte[] poolScriptPubKey = null!;
    protected readonly ConcurrentDictionary<string, bool> submissions = new(StringComparer.OrdinalIgnoreCase);
    protected byte[] blockTargetBytes = null!;
    protected byte[] previousBlockHashInternal = null!;
    protected uint bitsCompact;
    protected byte[] coinbaseFinal = null!;
    protected string coinbaseFinalHex = null!;
    protected byte[] coinbaseInitial = null!;
    protected string coinbaseInitialHex = null!;
    protected string[] merkleBranchesHex = null!;
    protected MerkleTree mt = null!;

    ///////////////////////////////////////////
    // GetJobParams related properties

    protected object[] jobParams = null!;
    protected string previousBlockHashReversedHex = null!;
    protected long rewardToPoolSatoshi;

    // serialization constants
    protected byte[] scriptSigFinalBytes = null!;

    protected static readonly byte[] sha256Empty = new byte[32];
    protected uint txVersion = 1u; // transaction version (currently 1) - see https://en.bitcoin.it/wiki/Transaction

    protected static readonly uint txInputCount = 1u;
    protected static readonly uint txInPrevOutIndex = uint.MaxValue;
    protected const uint TxInSequenceBip54 = 0xfffffffeu;
    protected const int MaxCoinbaseAuxFlagsBytes = 32;
    protected uint txLockTime;

    protected virtual void BuildMerkleBranches()
    {
        var transactionHashes = BlockTemplate.Transactions
            .Select(tx => (tx.TxId ?? tx.Hash)!
                .HexToByteArray()
                .ReverseInPlace())
            .ToArray();

        mt = new MerkleTree(transactionHashes);

        merkleBranchesHex = mt.Steps
            .Select(x => x.ToHexString())
            .ToArray();
    }

    protected virtual void BuildCoinbase()
    {
        var sigScriptInitial = GenerateScriptSigInitial();

        var sigScriptLength = (uint) (
            sigScriptInitial.Length +
            extraNoncePlaceHolderLength +
            scriptSigFinalBytes.Length);

        if(sigScriptLength is < 2 or > 100)
            throw new InvalidOperationException($"Coinbase scriptSig length {sigScriptLength} violates Bitcoin consensus bounds [2..100]");

        rewardToPoolSatoshi = BlockTemplate.CoinbaseValue;
        // BIP54: set nLockTime = height - 1 and nSequence != 0xffffffff
        txLockTime = BlockTemplate.Height > 0 ? BlockTemplate.Height - 1 : 0u;

        var writer = new ArrayBufferWriter<byte>(256);

        // build coinbase initial
        BitcoinUtils.WriteUInt32LE(writer, txVersion);
        BitcoinUtils.WriteVarInt(writer, txInputCount);
        writer.Write(sha256Empty);
        BitcoinUtils.WriteUInt32LE(writer, txInPrevOutIndex);
        BitcoinUtils.WriteVarInt(writer, sigScriptLength);
        writer.Write(sigScriptInitial);

        coinbaseInitial = writer.WrittenSpan.ToArray();
        coinbaseInitialHex = coinbaseInitial.ToHexString();

        // build coinbase final
        writer.ResetWrittenCount();
        writer.Write(scriptSigFinalBytes);
        BitcoinUtils.WriteUInt32LE(writer, TxInSequenceBip54);
        WriteOutputs(writer);
        BitcoinUtils.WriteUInt32LE(writer, txLockTime);

        coinbaseFinal = writer.WrittenSpan.ToArray();
        coinbaseFinalHex = coinbaseFinal.ToHexString();
    }

    protected virtual void WriteOutputs(IBufferWriter<byte> writer)
    {
        var withDefaultWitnessCommitment = !string.IsNullOrEmpty(BlockTemplate.DefaultWitnessCommitment);
        ulong outputCount = withDefaultWitnessCommitment ? 2u : 1u;

        BitcoinUtils.WriteVarInt(writer, outputCount);

        if(withDefaultWitnessCommitment)
        {
            var raw = Convert.FromHexString(BlockTemplate.DefaultWitnessCommitment!);
            BitcoinUtils.WriteInt64LE(writer, 0);
            BitcoinUtils.WriteVarInt(writer, (ulong) raw.Length);
            writer.Write(raw);
        }

        BitcoinUtils.WriteInt64LE(writer, rewardToPoolSatoshi);
        BitcoinUtils.WriteVarInt(writer, (ulong) poolScriptPubKey.Length);
        writer.Write(poolScriptPubKey);
    }

    protected virtual byte[] GenerateScriptSigInitial()
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var writer = new ArrayBufferWriter<byte>(64);

        // BIP34 block height
        BitcoinUtils.WriteScriptPushInt(writer, BlockTemplate.Height);

        // Optional non-consensus coinbaseaux.flags (clamped to preserve [2..100] byte scriptSig cap)
        var flags = BlockTemplate.CoinbaseAux?.Flags;
        if(!string.IsNullOrWhiteSpace(flags) && flags.Length % 2 == 0 && flags.Length <= MaxCoinbaseAuxFlagsBytes * 2 && BitcoinUtils.IsHexString(flags))
        {
            var flagBytes = Convert.FromHexString(flags);
            BitcoinUtils.WriteScriptPushData(writer, flagBytes);
        }

        // Timestamp + pushdata length opcode for ExtraNonce1 || ExtraNonce2 so scriptSig parses cleanly in bitcoind
        BitcoinUtils.WriteScriptPushInt(writer, now);
        var extranoncePushSpan = writer.GetSpan(1);
        extranoncePushSpan[0] = (byte) extraNoncePlaceHolderLength;
        writer.Advance(1);

        return writer.WrittenSpan.ToArray();
    }

    protected bool RegisterSubmit(string extraNonce1, string extraNonce2, string nTime, string nonce, uint versionBits)
    {
        var key = new StringBuilder()
            .Append(extraNonce1)
            .Append(extraNonce2)
            .Append(nTime)
            .Append(nonce)
            .Append(versionBits.ToString("x8", CultureInfo.InvariantCulture))
            .ToString();

        return submissions.TryAdd(key, true);
    }

    protected void SerializeHeader(ReadOnlySpan<byte> coinbaseHash, uint nTime, uint nonce, uint? versionMask, uint? versionBits, Span<byte> destination)
    {
        Span<byte> merkleRoot = stackalloc byte[32];
        mt.WithFirst(coinbaseHash, merkleRoot);

        var version = BlockTemplate.Version;

        // Overt-ASIC boost
        if(versionMask.HasValue && versionBits.HasValue)
            version = (version & ~versionMask.Value) | (versionBits.Value & versionMask.Value);

        BinaryPrimitives.WriteUInt32LittleEndian(destination[0..4], version);
        previousBlockHashInternal.CopyTo(destination[4..36]);
        merkleRoot.CopyTo(destination[36..68]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[68..72], nTime);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[72..76], bitsCompact);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[76..80], nonce);
    }

    protected virtual (Share Share, string? BlockHex) ProcessShareInternal(
        StratumConnection worker, string extraNonce2, uint nTime, uint nonce, uint? versionBits)
    {
        var context = worker.Context;
        var extraNonce1 = context.ExtraNonce1;

        // build coinbase
        var coinbase = SerializeCoinbase(extraNonce1, extraNonce2);
        Span<byte> coinbaseHash = stackalloc byte[32];
        Sha256D.Digest(coinbase, coinbaseHash);

        // hash block-header
        Span<byte> headerBytes = stackalloc byte[80];
        SerializeHeader(coinbaseHash, nTime, nonce, context.VersionRollingMask, versionBits, headerBytes);
        Span<byte> headerHash = stackalloc byte[32];
        Sha256D.Digest(headerBytes, headerHash);

        // calc share-diff
        var shareDiff = (double) new BigRational(BitcoinConstants.Diff1, headerHash.ToBigInteger()) * BitcoinConstants.ShareMultiplier;
        var stratumDifficulty = context.Difficulty;
        var ratio = shareDiff / stratumDifficulty;

        // check if the share meets the much harder block difficulty (block candidate)
        var isBlockCandidate = BitcoinUtils.IsLessThanOrEqual256(headerHash, blockTargetBytes);

        // test if share meets at least workers current difficulty
        if(!isBlockCandidate && ratio < 0.99)
        {
            // check if share matched the previous difficulty from before a vardiff retarget
            if(context.VarDiff?.LastUpdate != null && context.PreviousDifficulty.HasValue)
            {
                ratio = shareDiff / context.PreviousDifficulty.Value;

                if(ratio < 0.99)
                    throw new StratumException(StratumError.LowDifficultyShare, $"low difficulty share ({shareDiff})");

                // use previous difficulty
                stratumDifficulty = context.PreviousDifficulty.Value;
            }

            else
                throw new StratumException(StratumError.LowDifficultyShare, $"low difficulty share ({shareDiff})");
        }

        var result = new Share
        {
            BlockHeight = BlockTemplate.Height,
            NetworkDifficulty = Difficulty,
            Difficulty = stratumDifficulty / BitcoinConstants.ShareMultiplier,
        };

        if(isBlockCandidate)
        {
            result.IsBlockCandidate = true;

            Span<byte> blockHash = stackalloc byte[32];
            Sha256D.DigestReversed(headerBytes, blockHash);
            result.BlockHash = blockHash.ToHexString();

            var blockBytes = SerializeBlock(headerBytes, coinbase);
            var blockHex = blockBytes.ToHexString();

            return (result, blockHex);
        }

        return (result, null);
    }

    protected virtual byte[] SerializeCoinbase(string extraNonce1, string extraNonce2)
    {
        var extraNonce1Bytes = extraNonce1.HexToByteArray();
        var extraNonce2Bytes = extraNonce2.HexToByteArray();

        var totalLength = coinbaseInitial.Length + extraNonce1Bytes.Length + extraNonce2Bytes.Length + coinbaseFinal.Length;
        var result = new byte[totalLength];
        var span = result.AsSpan();

        coinbaseInitial.CopyTo(span);
        span = span[coinbaseInitial.Length..];
        extraNonce1Bytes.CopyTo(span);
        span = span[extraNonce1Bytes.Length..];
        extraNonce2Bytes.CopyTo(span);
        span = span[extraNonce2Bytes.Length..];
        coinbaseFinal.CopyTo(span);

        return result;
    }

    protected virtual byte[] SerializeBlock(ReadOnlySpan<byte> header, ReadOnlySpan<byte> coinbase)
    {
        var hasWitnessCommitment = !string.IsNullOrEmpty(BlockTemplate.DefaultWitnessCommitment);
        var witnessOverhead = hasWitnessCommitment ? 36 : 0; // 2-byte marker/flag + 34-byte witness stack item
        var writer = new ArrayBufferWriter<byte>(header.Length + 9 + coinbase.Length + witnessOverhead);
        writer.Write(header);
        BitcoinUtils.WriteVarInt(writer, (ulong) BlockTemplate.Transactions.Length + 1);

        if(hasWitnessCommitment)
        {
            // BIP141 witness coinbase serialization: version + marker(0x00) + flag(0x01) + inputs/outputs + witness + locktime
            writer.Write(coinbase[..4]);

            var markerFlag = writer.GetSpan(2);
            markerFlag[0] = 0x00;
            markerFlag[1] = 0x01;
            writer.Advance(2);

            writer.Write(coinbase[4..^4]);

            var witness = writer.GetSpan(34);
            witness[0] = 0x01; // 1 witness stack element
            witness[1] = 0x20; // 32 bytes (witness reserved value = 0)
            witness[2..34].Clear();
            writer.Advance(34);

            writer.Write(coinbase[^4..]);
        }
        else
        {
            writer.Write(coinbase);
        }

        foreach(var tx in BlockTemplate.Transactions)
            writer.Write(Convert.FromHexString(tx.Data));

        return writer.WrittenSpan.ToArray();
    }

    #region API-Surface

    public BlockTemplate BlockTemplate { get; protected set; } = null!;
    public double Difficulty { get; protected set; }

    public string JobId { get; protected set; } = null!;

    public void Init(BlockTemplate blockTemplate, string jobId,
        PoolConfig pc, ClusterConfig cc, TimeProvider clock,
        byte[] poolScriptPubKey)
    {
        Contract.RequiresNonNull(blockTemplate);
        Contract.RequiresNonNull(pc);
        Contract.RequiresNonNull(cc);
        Contract.RequiresNonNull(clock);
        Contract.RequiresNonNull(poolScriptPubKey);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(jobId));

        txVersion = BitcoinConstants.CoinbaseTxVersion;
        BitcoinUtils.ValidateBlockTemplate(blockTemplate);
        this.clock = clock;
        this.poolScriptPubKey = poolScriptPubKey;
        BlockTemplate = blockTemplate;
        JobId = jobId;

        var coinbaseString = !string.IsNullOrEmpty(cc.PaymentProcessing?.CoinbaseString) ?
            cc.PaymentProcessing.CoinbaseString.Trim() : "Miningcore";

        var coinbaseWriter = new ArrayBufferWriter<byte>(coinbaseString.Length + 5);
        BitcoinUtils.WriteScriptPushData(coinbaseWriter, Encoding.UTF8.GetBytes(coinbaseString));
        scriptSigFinalBytes = coinbaseWriter.WrittenSpan.ToArray();

        bitsCompact = uint.Parse(BlockTemplate.Bits, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        if(!string.IsNullOrEmpty(BlockTemplate.Target))
        {
            var target = BitcoinUtils.ParseUnsignedBigEndianHex(BlockTemplate.Target);
            Difficulty = BitcoinUtils.TargetToDifficulty(target);
            blockTargetBytes = BitcoinUtils.HexTargetToLittleEndianBytes32(BlockTemplate.Target);
        }
        else
        {
            var target = BitcoinUtils.CompactBitsToTarget(bitsCompact);
            Difficulty = BitcoinUtils.TargetToDifficulty(target);
            blockTargetBytes = BitcoinUtils.TargetToLittleEndianBytes32(target);
        }

        previousBlockHashInternal = Convert.FromHexString(BlockTemplate.PreviousBlockhash);
        Array.Reverse(previousBlockHashInternal);

        extraNoncePlaceHolderLength = BitcoinConstants.ExtranoncePlaceHolderLength;

        previousBlockHashReversedHex = BlockTemplate.PreviousBlockhash
            .HexToByteArray()
            .ReverseByteOrder()
            .ToHexString();

        BuildMerkleBranches();
        BuildCoinbase();

        jobParams = new object[]
        {
            JobId,
            previousBlockHashReversedHex,
            coinbaseInitialHex,
            coinbaseFinalHex,
            merkleBranchesHex,
            BlockTemplate.Version.ToStringHex8(),
            BlockTemplate.Bits,
            BlockTemplate.CurTime.ToStringHex8(),
            false
        };
    }

    public string BuildSampleCoinbaseHex()
    {
        var dummyExtraNonce1 = new string('0', BitcoinExtraNonceProvider.ByteSize * 2);
        var dummyExtraNonce2 = new string('0', (extraNoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize) * 2);
        return SerializeCoinbase(dummyExtraNonce1, dummyExtraNonce2).ToHexString();
    }

    public object GetJobParams(bool isNew)
    {
        jobParams[^1] = isNew;
        return jobParams;
    }

    public virtual (Share Share, string? BlockHex) ProcessShare(StratumConnection worker,
        string extraNonce2, string nTime, string nonce, string? versionBits = null)
    {
        Contract.RequiresNonNull(worker);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(extraNonce2));
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nTime));
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nonce));

        var context = worker.Context;

        // validate extraNonce2
        var expectedExtraNonce2HexLength = (extraNoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize) * 2;
        if(extraNonce2.Length != expectedExtraNonce2HexLength || !BitcoinUtils.IsHexString(extraNonce2))
            throw new StratumException(StratumError.Other, "incorrect size or format of extranonce2");

        // validate nTime against consensus mintime (or curtime if mintime unavailable) and +2h future bound
        if(nTime.Length != 8 || !uint.TryParse(nTime, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var nTimeInt))
            throw new StratumException(StratumError.Other, "incorrect size or format of ntime");

        var minTime = BlockTemplate.MinTime > 0 ? BlockTemplate.MinTime : BlockTemplate.CurTime;
        if(nTimeInt < minTime || nTimeInt > clock.GetUtcNow().ToUnixTimeSeconds() + 7200)
            throw new StratumException(StratumError.Other, "ntime out of range");

        // validate nonce
        if(nonce.Length != 8 || !uint.TryParse(nonce, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var nonceInt))
            throw new StratumException(StratumError.Other, "incorrect size or format of nonce");

        // validate version-bits (overt ASIC boost)
        uint versionBitsInt = 0;

        if(context.VersionRollingMask.HasValue && versionBits != null)
        {
            if(versionBits.Length != 8 || !uint.TryParse(versionBits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out versionBitsInt))
                throw new StratumException(StratumError.Other, "incorrect size or format of versionbits");

            // enforce that only bits covered by current mask are changed by miner
            if((versionBitsInt & ~context.VersionRollingMask.Value) != 0)
                throw new StratumException(StratumError.Other, "rolling-version mask violation");
        }

        // dupe check
        if(!RegisterSubmit(context.ExtraNonce1, extraNonce2, nTime, nonce, versionBitsInt))
            throw new StratumException(StratumError.DuplicateShare, "duplicate share");

        return ProcessShareInternal(worker, extraNonce2, nTimeInt, nonceInt, versionBitsInt);
    }

    #endregion // API-Surface
}
