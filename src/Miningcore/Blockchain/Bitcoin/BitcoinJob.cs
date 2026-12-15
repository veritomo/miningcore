using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Crypto;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Stratum;
using Contract = Miningcore.Contracts.Contract;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJob
{
    private TimeProvider clock = null!;
    private int extraNoncePlaceHolderLength;

    private byte[] poolScriptPubKey = null!;
    private readonly record struct SubmissionKey(uint ExtraNonce1, uint ExtraNonce2, uint NTime, uint Nonce, uint VersionBits);

    private readonly ConcurrentDictionary<SubmissionKey, byte> submissions = new();
    private byte[] blockTargetBytes = null!;
    private byte[] previousBlockHashInternal = null!;
    private uint bitsCompact;
    private byte[] coinbaseFinal = null!;
    private string coinbaseFinalHex = null!;
    private byte[] coinbaseInitial = null!;
    private string coinbaseInitialHex = null!;
    private string[] merkleBranchesHex = null!;
    private MerkleTree mt = null!;
    private byte[] txCountVarIntHexUtf8 = [];
    private byte[] transactionsHexUtf8 = [];

    ///////////////////////////////////////////
    // GetJobParams related properties

    private object[] jobParamsClean = null!;
    private object[] jobParamsUpdate = null!;
    private string previousBlockHashReversedHex = null!;
    private long rewardToPoolSatoshi;

    // serialization constants
    private byte[] scriptSigFinalBytes = null!;

    private static readonly byte[] sha256Empty = new byte[32];
    private uint txVersion = 1u; // transaction version (currently 1) - see https://en.bitcoin.it/wiki/Transaction

    private const uint TxInputCount = 1u;
    private const uint TxInPrevOutIndex = uint.MaxValue;
    private const uint TxInSequenceBip54 = 0xfffffffeu;
    private const int MaxCoinbaseAuxFlagsBytes = 32;
    private uint txLockTime;

    internal readonly record struct ShareSubmissionResult(
        Share Share,
        byte[]? SubmitJsonUtf8,
        int BlockHexOffset,
        int BlockHexLength,
        string? CoinbaseTxId);

    private void BuildMerkleBranches()
    {
        var transactionHashes = BlockTemplate.Transactions
            .Select(tx => (tx.TxId ?? tx.Hash)!
                .HexToByteArray()
                .ReverseInPlace())
            .ToArray();

        mt = new MerkleTree(transactionHashes);

        merkleBranchesHex = [.. mt.Steps.Select(static x => x.ToHexString())];
    }

    private void BuildCoinbase()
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
        BitcoinUtils.WriteVarInt(writer, TxInputCount);
        writer.Write(sha256Empty);
        BitcoinUtils.WriteUInt32LE(writer, TxInPrevOutIndex);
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

    private void WriteOutputs(IBufferWriter<byte> writer)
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

    private byte[] GenerateScriptSigInitial()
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

    private bool RegisterSubmit(uint extraNonce1, uint extraNonce2, uint nTime, uint nonce, uint versionBits)
    {
        return submissions.TryAdd(new SubmissionKey(extraNonce1, extraNonce2, nTime, nonce, versionBits), 0);
    }

    private void SerializeHeader(ReadOnlySpan<byte> coinbaseHash, uint nTime, uint nonce, uint? versionMask, uint? versionBits, Span<byte> destination)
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

    private ShareSubmissionResult ProcessShareInternal(
        StratumConnection worker, string extraNonce2, uint nTime, uint nonce, uint? versionBits, bool useSubmitBlockMethod)
    {
        var context = worker.Context;
        var extraNonce1 = context.ExtraNonce1;

        // build coinbase without heap allocation for standard coinbase sizes
        var totalCoinbaseLength = coinbaseInitial.Length + (extraNonce1.Length / 2) + (extraNonce2.Length / 2) + coinbaseFinal.Length;
        byte[]? pooledCoinbase = totalCoinbaseLength <= 512 ? null : ArrayPool<byte>.Shared.Rent(totalCoinbaseLength);
        Span<byte> coinbase = pooledCoinbase is null
            ? stackalloc byte[512]
            : pooledCoinbase;
        coinbase = coinbase[..totalCoinbaseLength];

        try
        {
            SerializeCoinbase(extraNonce1, extraNonce2, coinbase);
            Span<byte> coinbaseHash = stackalloc byte[32];
            Sha256D.Digest(coinbase, coinbaseHash);

            // hash block-header
            Span<byte> headerBytes = stackalloc byte[80];
            SerializeHeader(coinbaseHash, nTime, nonce, context.VersionRollingMask, versionBits, headerBytes);
            Span<byte> headerHash = stackalloc byte[32];
            Sha256D.Digest(headerBytes, headerHash);

            // calc share-diff without BigInteger/BigRational heap allocations
            var headerHashDouble = BitcoinUtils.LittleEndianBytes32ToDouble(headerHash);
            var shareDiff = headerHashDouble > 0d
                ? (BitcoinConstants.Diff1Double / headerHashDouble) * BitcoinConstants.ShareMultiplier
                : double.PositiveInfinity;

            var stratumDifficulty = context.Difficulty;
            var ratio = shareDiff / stratumDifficulty;

            // check if the share meets the much harder block difficulty (block candidate)
            var isBlockCandidate = BitcoinUtils.IsLessThanOrEqual256(headerHash, blockTargetBytes);

            // test if share meets at least workers current difficulty
            if(!isBlockCandidate && ratio < 0.99)
            {
                // check if share matched the previous difficulty from before a vardiff retarget or suggest_difficulty
                if(context.PreviousDifficulty.HasValue &&
                   (context.VarDiff?.LastUpdate != null ||
                    (context.LastDifficultyChangeTimestamp != 0 &&
                     Stopwatch.GetElapsedTime(context.LastDifficultyChangeTimestamp) < TimeSpan.FromSeconds(30))))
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

                Span<byte> coinbaseTxIdBytes = stackalloc byte[32];
                coinbaseHash.CopyTo(coinbaseTxIdBytes);
                coinbaseTxIdBytes.Reverse();
                var coinbaseTxId = Convert.ToHexStringLower(coinbaseTxIdBytes);

                var (submitJsonUtf8, blockHexOffset, blockHexLength) = BuildSubmitBlockJsonUtf8(headerBytes, coinbase, useSubmitBlockMethod);

                return new ShareSubmissionResult(result, submitJsonUtf8, blockHexOffset, blockHexLength, coinbaseTxId);
            }

            return new ShareSubmissionResult(result, null, 0, 0, null);
        }
        finally
        {
            if(pooledCoinbase != null)
                ArrayPool<byte>.Shared.Return(pooledCoinbase);
        }
    }

    private int SerializeCoinbase(ReadOnlySpan<char> extraNonce1, ReadOnlySpan<char> extraNonce2, Span<byte> destination)
    {
        var en1Len = extraNonce1.Length / 2;
        var en2Len = extraNonce2.Length / 2;
        var totalLength = coinbaseInitial.Length + en1Len + en2Len + coinbaseFinal.Length;

        var span = destination;
        coinbaseInitial.CopyTo(span);
        span = span[coinbaseInitial.Length..];

        if(Convert.FromHexString(extraNonce1, span[..en1Len], out _, out var written1) != OperationStatus.Done || written1 != en1Len)
            throw new FormatException("Invalid extraNonce1 hex");
        span = span[en1Len..];

        if(Convert.FromHexString(extraNonce2, span[..en2Len], out _, out var written2) != OperationStatus.Done || written2 != en2Len)
            throw new FormatException("Invalid extraNonce2 hex");
        span = span[en2Len..];

        coinbaseFinal.CopyTo(span);
        return totalLength;
    }

    internal (byte[] Payload, int BlockHexOffset, int BlockHexLength) BuildSubmitBlockJsonUtf8(
        ReadOnlySpan<byte> header,
        ReadOnlySpan<byte> coinbase,
        bool useSubmitBlockMethod)
    {
        ReadOnlySpan<byte> prefix = useSubmitBlockMethod
            ? "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"submitblock\",\"params\":[\""u8
            : "{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"getblocktemplate\",\"params\":[{\"mode\":\"submit\",\"data\":\""u8;

        ReadOnlySpan<byte> suffix = useSubmitBlockMethod
            ? "\"]}"u8
            : "\"}]}"u8;

        var blockHexLength = GetBlockHexLength(coinbase.Length);
        var payload = new byte[prefix.Length + blockHexLength + suffix.Length];
        var span = payload.AsSpan();

        prefix.CopyTo(span);
        WriteBlockHexUtf8(header, coinbase, span.Slice(prefix.Length, blockHexLength));
        suffix.CopyTo(span[(prefix.Length + blockHexLength)..]);

        return (payload, prefix.Length, blockHexLength);
    }

    internal string SerializeBlockHex(ReadOnlySpan<byte> header, ReadOnlySpan<byte> coinbase)
    {
        var blockHexLength = GetBlockHexLength(coinbase.Length);
        var buffer = new byte[blockHexLength];
        WriteBlockHexUtf8(header, coinbase, buffer);
        return Encoding.ASCII.GetString(buffer);
    }

    private int GetBlockHexLength(int coinbaseByteLength)
    {
        var hasWitnessCommitment = !string.IsNullOrEmpty(BlockTemplate.DefaultWitnessCommitment);
        var witnessOverhead = hasWitnessCommitment ? 36 : 0; // 2-byte marker/flag + 34-byte witness stack item
        return (80 + coinbaseByteLength + witnessOverhead) * 2 + txCountVarIntHexUtf8.Length + transactionsHexUtf8.Length;
    }

    private void WriteBlockHexUtf8(ReadOnlySpan<byte> header, ReadOnlySpan<byte> coinbase, Span<byte> destination)
    {
        var pos = 0;

        WriteLowerHexUtf8(header, destination[pos..]);
        pos += header.Length * 2;

        txCountVarIntHexUtf8.CopyTo(destination[pos..]);
        pos += txCountVarIntHexUtf8.Length;

        var hasWitnessCommitment = !string.IsNullOrEmpty(BlockTemplate.DefaultWitnessCommitment);
        if(hasWitnessCommitment)
        {
            // BIP141 witness coinbase serialization: version + marker(0x00) + flag(0x01) + inputs/outputs + witness + locktime
            WriteLowerHexUtf8(coinbase[..4], destination[pos..]);
            pos += 8;

            "0001"u8.CopyTo(destination[pos..]);
            pos += 4;

            var body = coinbase[4..^4];
            WriteLowerHexUtf8(body, destination[pos..]);
            pos += body.Length * 2;

            Span<byte> witness = stackalloc byte[34];
            witness[0] = 0x01; // 1 witness stack element
            witness[1] = 0x20; // 32 bytes (witness reserved value = 0)
            witness[2..34].Clear();
            WriteLowerHexUtf8(witness, destination[pos..]);
            pos += 68;

            WriteLowerHexUtf8(coinbase[^4..], destination[pos..]);
            pos += 8;
        }
        else
        {
            WriteLowerHexUtf8(coinbase, destination[pos..]);
            pos += coinbase.Length * 2;
        }

        if(transactionsHexUtf8.Length > 0)
            transactionsHexUtf8.CopyTo(destination[pos..]);
    }

    private static void WriteLowerHexUtf8(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        for(var i = 0; i < source.Length; i++)
        {
            var b = source[i];
            destination[i * 2] = hex[b >> 4];
            destination[(i * 2) + 1] = hex[b & 0x0f];
        }
    }

    private static ReadOnlyMemory<byte> BuildNotifyLine(
        string jobId,
        string previousBlockHashReversedHex,
        string coinbaseInitialHex,
        string coinbaseFinalHex,
        string[] merkleBranchesHex,
        string versionHex,
        string bitsHex,
        string curTimeHex,
        bool cleanJobs)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteString("jsonrpc", "2.0");
        writer.WriteString("method", BitcoinStratumMethods.MiningNotify);
        writer.WriteStartArray("params");
        writer.WriteStringValue(jobId);
        writer.WriteStringValue(previousBlockHashReversedHex);
        writer.WriteStringValue(coinbaseInitialHex);
        writer.WriteStringValue(coinbaseFinalHex);
        writer.WriteStartArray();
        foreach(var branch in merkleBranchesHex)
            writer.WriteStringValue(branch);
        writer.WriteEndArray();
        writer.WriteStringValue(versionHex);
        writer.WriteStringValue(bitsHex);
        writer.WriteStringValue(curTimeHex);
        writer.WriteBooleanValue(cleanJobs);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();

        var newline = buffer.GetSpan(1);
        newline[0] = (byte) '\n';
        buffer.Advance(1);

        return buffer.WrittenMemory.ToArray();
    }

    #region API-Surface

    public BlockTemplate BlockTemplate { get; private set; } = null!;
    public double Difficulty { get; private set; }
    public string JobId { get; private set; } = null!;
    public ReadOnlyMemory<byte> NotifyCleanBytes { get; private set; }
    public ReadOnlyMemory<byte> NotifyUpdateBytes { get; private set; }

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

        var txCountWriter = new ArrayBufferWriter<byte>(9);
        BitcoinUtils.WriteVarInt(txCountWriter, (ulong) BlockTemplate.Transactions.Length + 1);
        txCountVarIntHexUtf8 = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(txCountWriter.WrittenSpan));

        if(BlockTemplate.Transactions.Length > 0)
        {
            var totalTxHexLen = 0;
            foreach(var tx in BlockTemplate.Transactions)
                totalTxHexLen += tx.Data.Length;

            transactionsHexUtf8 = new byte[totalTxHexLen];
            var dest = transactionsHexUtf8.AsSpan();
            foreach(var tx in BlockTemplate.Transactions)
            {
                Encoding.ASCII.GetBytes(tx.Data, dest);
                dest = dest[tx.Data.Length..];
            }
        }
        else
        {
            transactionsHexUtf8 = [];
        }

        BuildMerkleBranches();
        BuildCoinbase();

        var versionHex = BlockTemplate.Version.ToStringHex8();
        var curTimeHex = BlockTemplate.CurTime.ToStringHex8();

        jobParamsClean =
        [
            JobId,
            previousBlockHashReversedHex,
            coinbaseInitialHex,
            coinbaseFinalHex,
            merkleBranchesHex,
            versionHex,
            BlockTemplate.Bits,
            curTimeHex,
            true
        ];

        jobParamsUpdate =
        [
            JobId,
            previousBlockHashReversedHex,
            coinbaseInitialHex,
            coinbaseFinalHex,
            merkleBranchesHex,
            versionHex,
            BlockTemplate.Bits,
            curTimeHex,
            false
        ];

        NotifyCleanBytes = BuildNotifyLine(
            JobId, previousBlockHashReversedHex, coinbaseInitialHex, coinbaseFinalHex,
            merkleBranchesHex, versionHex, BlockTemplate.Bits, curTimeHex, true);

        NotifyUpdateBytes = BuildNotifyLine(
            JobId, previousBlockHashReversedHex, coinbaseInitialHex, coinbaseFinalHex,
            merkleBranchesHex, versionHex, BlockTemplate.Bits, curTimeHex, false);
    }

    public string BuildSampleCoinbaseHex()
    {
        var dummyExtraNonce1 = new string('0', BitcoinExtraNonceProvider.ByteSize * 2);
        var dummyExtraNonce2 = new string('0', (extraNoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize) * 2);
        var totalLength = coinbaseInitial.Length + (dummyExtraNonce1.Length / 2) + (dummyExtraNonce2.Length / 2) + coinbaseFinal.Length;
        Span<byte> buffer = totalLength <= 512 ? stackalloc byte[512] : new byte[totalLength];
        buffer = buffer[..totalLength];
        SerializeCoinbase(dummyExtraNonce1, dummyExtraNonce2, buffer);
        return buffer.ToHexString();
    }

    public object GetJobParams(bool isNew)
    {
        return isNew ? jobParamsClean : jobParamsUpdate;
    }

    public (Share Share, string? BlockHex) ProcessShare(StratumConnection worker,
        string extraNonce2, string nTime, string nonce, string? versionBits = null)
    {
        var submission = ProcessShareForSubmission(worker, extraNonce2, nTime, nonce, versionBits, useSubmitBlockMethod: true);
        if(submission.SubmitJsonUtf8 == null)
            return (submission.Share, null);

        var blockHex = Encoding.ASCII.GetString(submission.SubmitJsonUtf8.AsSpan(submission.BlockHexOffset, submission.BlockHexLength));
        return (submission.Share, blockHex);
    }

    internal ShareSubmissionResult ProcessShareForSubmission(StratumConnection worker,
        string extraNonce2, string nTime, string nonce, string? versionBits, bool useSubmitBlockMethod)
    {
        Contract.RequiresNonNull(worker);
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(extraNonce2));
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nTime));
        Contract.Requires<ArgumentException>(!string.IsNullOrEmpty(nonce));

        var context = worker.Context;

        // validate extraNonce2
        var expectedExtraNonce2HexLength = (extraNoncePlaceHolderLength - BitcoinExtraNonceProvider.ByteSize) * 2;
        if(extraNonce2.Length != expectedExtraNonce2HexLength ||
           !BitcoinUtils.IsHexString(extraNonce2) ||
           !uint.TryParse(extraNonce2, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var extraNonce2Int))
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
        var extraNonce1Int = uint.Parse(context.ExtraNonce1, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if(!RegisterSubmit(extraNonce1Int, extraNonce2Int, nTimeInt, nonceInt, versionBitsInt))
            throw new StratumException(StratumError.DuplicateShare, "duplicate share");

        return ProcessShareInternal(worker, extraNonce2, nTimeInt, nonceInt, versionBitsInt, useSubmitBlockMethod);
    }

    #endregion // API-Surface
}
