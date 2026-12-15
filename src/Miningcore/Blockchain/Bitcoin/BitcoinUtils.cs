using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Util;

namespace Miningcore.Blockchain.Bitcoin;

public enum BitcoinNetwork
{
    Main,
    Test,
    RegTest,
    Signet
}

public static class BitcoinUtils
{
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private const string Bech32Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const uint Bech32Const = 1u;
    private const uint Bech32mConst = 0x2bc830a3u;
    private static readonly uint[] Bech32Generator = [0x3b6a57b2u, 0x26508e6du, 0x1ea119fau, 0x3d4233ddu, 0x2a1462b3u];

    public static bool IsHexString(ReadOnlySpan<char> value)
    {
        foreach(var c in value)
        {
            if(!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Validates critical BIP22/BIP23 getblocktemplate fields and enforces mandatory ('!') rules.
    /// </summary>
    public static void ValidateBlockTemplate(BlockTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);

        if(string.IsNullOrEmpty(template.PreviousBlockhash) || template.PreviousBlockhash.Length != 64 || !IsHexString(template.PreviousBlockhash))
            throw new InvalidOperationException($"Invalid getblocktemplate previousblockhash '{template.PreviousBlockhash}'");

        if(string.IsNullOrEmpty(template.Bits) || template.Bits.Length != 8 || !IsHexString(template.Bits))
            throw new InvalidOperationException($"Invalid getblocktemplate bits '{template.Bits}'");

        if(!string.IsNullOrEmpty(template.Target) && (template.Target.Length != 64 || !IsHexString(template.Target)))
            throw new InvalidOperationException($"Invalid getblocktemplate target '{template.Target}'");

        if(template.CurTime == 0)
            throw new InvalidOperationException("Invalid getblocktemplate curtime 0");

        if(template.Rules == null)
            return;

        foreach(var rule in template.Rules)
        {
            if(string.IsNullOrEmpty(rule) || rule[0] != '!')
                continue;

            var ruleName = rule.AsSpan(1);
            if(!ruleName.Equals("segwit", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsupported mandatory getblocktemplate rule '{rule}'");
        }
    }

    public static BitcoinNetwork ParseNetwork(string chain)
    {
        if(string.IsNullOrWhiteSpace(chain))
            throw new ArgumentException("Chain name must not be empty", nameof(chain));

        return chain.Trim().ToLowerInvariant() switch
        {
            "main" or "mainnet" => BitcoinNetwork.Main,
            "test" or "testnet" or "testnet3" or "testnet4" => BitcoinNetwork.Test,
            "regtest" => BitcoinNetwork.RegTest,
            "signet" => BitcoinNetwork.Signet,
            _ => throw new ArgumentException($"Unsupported Bitcoin network chain '{chain}'", nameof(chain))
        };
    }

    /// <summary>
    /// Converts a Bitcoin address (P2PKH Base58Check, P2SH Base58Check, SegWit v0 Bech32, or Taproot/witness v1+ Bech32m)
    /// into its consensus scriptPubKey bytes for the specified network.
    /// </summary>
    public static byte[] AddressToScriptPubKey(string address, BitcoinNetwork network)
    {
        if(string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Bitcoin address must not be empty", nameof(address));

        var expectedHrp = GetExpectedHrp(network);

        var sepIndex = address.LastIndexOf('1');
        if(sepIndex > 0 && address[..sepIndex].Equals(expectedHrp, StringComparison.OrdinalIgnoreCase))
            return DecodeSegwitAddressToScriptPubKey(address, expectedHrp);

        return DecodeBase58AddressToScriptPubKey(address, network);
    }

    /// <summary>
    /// Non-throwing validation and scriptPubKey decoding for hot-path Stratum worker authorization.
    /// </summary>
    public static bool TryAddressToScriptPubKey(string? address, BitcoinNetwork network, out byte[] scriptPubKey)
    {
        scriptPubKey = [];
        if(string.IsNullOrWhiteSpace(address))
            return false;

        var expectedHrp = GetExpectedHrp(network);
        var sepIndex = address.LastIndexOf('1');
        if(sepIndex > 0 && address.AsSpan(0, sepIndex).Equals(expectedHrp, StringComparison.OrdinalIgnoreCase))
            return TryDecodeSegwitAddressToScriptPubKey(address, expectedHrp, out scriptPubKey, out _);

        return TryDecodeBase58AddressToScriptPubKey(address, network, out scriptPubKey, out _);
    }

    private static string GetExpectedHrp(BitcoinNetwork network) => network switch
    {
        BitcoinNetwork.Main => "bc",
        BitcoinNetwork.Test or BitcoinNetwork.Signet => "tb",
        BitcoinNetwork.RegTest => "bcrt",
        _ => throw new ArgumentOutOfRangeException(nameof(network))
    };

    private static byte[] DecodeBase58AddressToScriptPubKey(string address, BitcoinNetwork network)
    {
        if(!TryDecodeBase58AddressToScriptPubKey(address, network, out var script, out var error))
            throw new FormatException(error);

        return script;
    }

    private static bool TryDecodeBase58AddressToScriptPubKey(string address, BitcoinNetwork network, out byte[] script, out string? error)
    {
        script = [];
        error = null;

        if(!TryDecodeBase58Check(address, out var payload, out error))
            return false;

        if(payload.Length != 21)
        {
            error = $"Invalid Base58Check payload length {payload.Length} for address '{address}'";
            return false;
        }

        var version = payload[0];
        var hash = payload.AsSpan(1, 20);

        byte p2pkhVersion = network == BitcoinNetwork.Main ? (byte) 0x00 : (byte) 0x6f;
        byte p2shVersion = network == BitcoinNetwork.Main ? (byte) 0x05 : (byte) 0xc4;

        if(version == p2pkhVersion)
        {
            // OP_DUP OP_HASH160 <20> <hash20> OP_EQUALVERIFY OP_CHECKSIG
            script = new byte[25];
            script[0] = 0x76;
            script[1] = 0xa9;
            script[2] = 0x14;
            hash.CopyTo(script.AsSpan(3, 20));
            script[23] = 0x88;
            script[24] = 0xac;
            return true;
        }

        if(version == p2shVersion)
        {
            // OP_HASH160 <20> <hash20> OP_EQUAL
            script = new byte[23];
            script[0] = 0xa9;
            script[1] = 0x14;
            hash.CopyTo(script.AsSpan(2, 20));
            script[22] = 0x87;
            return true;
        }

        error = $"Address version byte 0x{version:x2} does not match network {network}";
        return false;
    }

    private static bool TryDecodeBase58Check(string input, out byte[] data, out string? error)
    {
        data = [];
        error = null;

        var value = BigInteger.Zero;
        foreach(var c in input)
        {
            var digit = Base58Alphabet.IndexOf(c);
            if(digit < 0)
            {
                error = $"Invalid Base58 character '{c}'";
                return false;
            }

            value = value * 58 + digit;
        }

        var leadingZeros = 0;
        while(leadingZeros < input.Length && input[leadingZeros] == '1')
            leadingZeros++;

        var raw = value.IsZero
            ? []
            : value.ToByteArray(isUnsigned: true, isBigEndian: true);

        var totalLength = leadingZeros + raw.Length;
        if(totalLength < 5)
        {
            error = "Base58Check data too short";
            return false;
        }

        var decoded = new byte[totalLength];
        raw.CopyTo(decoded, leadingZeros);

        var dataLen = decoded.Length - 4;
        Span<byte> hash1 = stackalloc byte[32];
        Span<byte> hash2 = stackalloc byte[32];
        SHA256.HashData(decoded.AsSpan(0, dataLen), hash1);
        SHA256.HashData(hash1, hash2);

        if(!hash2[..4].SequenceEqual(decoded.AsSpan(dataLen, 4)))
        {
            error = "Invalid Base58Check checksum";
            return false;
        }

        data = decoded[..dataLen];
        return true;
    }

    private static byte[] DecodeSegwitAddressToScriptPubKey(string address, string expectedHrp)
    {
        if(!TryDecodeSegwitAddressToScriptPubKey(address, expectedHrp, out var script, out var error))
            throw new FormatException(error);

        return script;
    }

    private static bool TryDecodeSegwitAddressToScriptPubKey(string address, string expectedHrp, out byte[] script, out string? error)
    {
        script = [];
        error = null;

        if(address.Length is < 8 or > 90)
        {
            error = "Invalid Bech32/Bech32m address length";
            return false;
        }

        bool hasLower = false, hasUpper = false;
        foreach(var c in address)
        {
            if(c is < (char) 33 or > (char) 126)
            {
                error = "Invalid character in Bech32 address";
                return false;
            }

            if(c is >= 'a' and <= 'z')
                hasLower = true;
            else if(c is >= 'A' and <= 'Z')
                hasUpper = true;
        }

        if(hasLower && hasUpper)
        {
            error = "Mixed case is not allowed in Bech32/Bech32m addresses";
            return false;
        }

        var lower = hasUpper ? address.ToLowerInvariant() : address;
        var sep = lower.LastIndexOf('1');
        if(sep < 1 || sep + 7 > lower.Length)
        {
            error = "Invalid Bech32 separator position";
            return false;
        }

        var hrp = lower[..sep];
        if(!hrp.Equals(expectedHrp, StringComparison.Ordinal))
        {
            error = $"Bech32 HRP '{hrp}' does not match expected '{expectedHrp}'";
            return false;
        }

        var dataLen = lower.Length - sep - 1;
        Span<int> data = stackalloc int[dataLen];
        for(var i = 0; i < dataLen; i++)
        {
            var idx = Bech32Charset.IndexOf(lower[sep + 1 + i]);
            if(idx < 0)
            {
                error = $"Invalid Bech32 data character '{lower[sep + 1 + i]}'";
                return false;
            }

            data[i] = idx;
        }

        var polymod = Bech32Polymod(hrp, data);
        var witnessVersion = data[0];
        if(witnessVersion > 16)
        {
            error = $"Unsupported witness version {witnessVersion}";
            return false;
        }

        var expectedConst = witnessVersion == 0 ? Bech32Const : Bech32mConst;
        if(polymod != expectedConst)
        {
            error = "Invalid Bech32/Bech32m checksum";
            return false;
        }

        if(!TryConvertBits(data.Slice(1, data.Length - 7), 5, 8, pad: false, out var program))
        {
            error = "Invalid Bech32 padding bits";
            return false;
        }

        if(program.Length is < 2 or > 40)
        {
            error = $"Invalid witness program length {program.Length}";
            return false;
        }

        if(witnessVersion == 0 && program.Length != 20 && program.Length != 32)
        {
            error = $"Invalid v0 witness program length {program.Length}";
            return false;
        }

        script = new byte[2 + program.Length];
        script[0] = witnessVersion == 0 ? (byte) 0x00 : (byte) (0x50 + witnessVersion);
        script[1] = (byte) program.Length;
        program.CopyTo(script.AsSpan(2));
        return true;
    }

    private static uint Bech32Polymod(string hrp, ReadOnlySpan<int> data)
    {
        uint chk = 1;
        foreach(var c in hrp)
            chk = Bech32PolymodStep(chk, (uint) (c >> 5));

        chk = Bech32PolymodStep(chk, 0);

        foreach(var c in hrp)
            chk = Bech32PolymodStep(chk, (uint) (c & 31));

        foreach(var v in data)
            chk = Bech32PolymodStep(chk, (uint) v);

        return chk;
    }

    private static uint Bech32PolymodStep(uint chk, uint value)
    {
        var top = chk >> 25;
        chk = ((chk & 0x1ffffffu) << 5) ^ value;
        for(var i = 0; i < 5; i++)
        {
            if(((top >> i) & 1) != 0)
                chk ^= Bech32Generator[i];
        }

        return chk;
    }

    private static bool TryConvertBits(ReadOnlySpan<int> data, int fromBits, int toBits, bool pad, out byte[] bytes)
    {
        var acc = 0;
        var bits = 0;
        var maxV = (1 << toBits) - 1;
        var maxAcc = (1 << (fromBits + toBits - 1)) - 1;
        var result = new List<byte>((data.Length * fromBits + toBits - 1) / toBits);

        foreach(var value in data)
        {
            acc = ((acc << fromBits) | value) & maxAcc;
            bits += fromBits;
            while(bits >= toBits)
            {
                bits -= toBits;
                result.Add((byte) ((acc >> bits) & maxV));
            }
        }

        if(pad)
        {
            if(bits > 0)
                result.Add((byte) ((acc << (toBits - bits)) & maxV));
        }
        else if(bits >= fromBits || ((acc << (toBits - bits)) & maxV) != 0)
        {
            bytes = [];
            return false;
        }

        bytes = [.. result];
        return true;
    }

    public static void WriteVarInt(IBufferWriter<byte> writer, ulong value)
    {
        if(value < 0xfd)
        {
            var span = writer.GetSpan(1);
            span[0] = (byte) value;
            writer.Advance(1);
        }
        else if(value <= 0xffff)
        {
            var span = writer.GetSpan(3);
            span[0] = 0xfd;
            BinaryPrimitives.WriteUInt16LittleEndian(span[1..], (ushort) value);
            writer.Advance(3);
        }
        else if(value <= 0xffffffff)
        {
            var span = writer.GetSpan(5);
            span[0] = 0xfe;
            BinaryPrimitives.WriteUInt32LittleEndian(span[1..], (uint) value);
            writer.Advance(5);
        }
        else
        {
            var span = writer.GetSpan(9);
            span[0] = 0xff;
            BinaryPrimitives.WriteUInt64LittleEndian(span[1..], value);
            writer.Advance(9);
        }
    }

    public static void WriteUInt32LE(IBufferWriter<byte> writer, uint value)
    {
        var span = writer.GetSpan(4);
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        writer.Advance(4);
    }

    public static void WriteInt64LE(IBufferWriter<byte> writer, long value)
    {
        var span = writer.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(span, value);
        writer.Advance(8);
    }

    public static void WriteScriptPushInt(IBufferWriter<byte> writer, long value)
    {
        if(value == 0)
        {
            var s = writer.GetSpan(1);
            s[0] = 0x00;
            writer.Advance(1);
            return;
        }

        if(value == -1)
        {
            var s = writer.GetSpan(1);
            s[0] = 0x4f;
            writer.Advance(1);
            return;
        }

        if(value is >= 1 and <= 16)
        {
            var s = writer.GetSpan(1);
            s[0] = (byte) (0x50 + value);
            writer.Advance(1);
            return;
        }

        Span<byte> buf = stackalloc byte[9];
        var negative = value < 0;
        var absValue = negative ? unchecked((ulong) -value) : (ulong) value;

        var len = 0;
        while(absValue > 0)
        {
            buf[len++] = (byte) (absValue & 0xff);
            absValue >>= 8;
        }

        if((buf[len - 1] & 0x80) != 0)
            buf[len++] = negative ? (byte) 0x80 : (byte) 0x00;
        else if(negative)
            buf[len - 1] |= 0x80;

        var outSpan = writer.GetSpan(1 + len);
        outSpan[0] = (byte) len;
        buf[..len].CopyTo(outSpan[1..]);
        writer.Advance(1 + len);
    }

    public static void WriteScriptPushData(IBufferWriter<byte> writer, ReadOnlySpan<byte> data)
    {
        if(data.IsEmpty)
        {
            var s = writer.GetSpan(1);
            s[0] = 0x00;
            writer.Advance(1);
            return;
        }

        if(data.Length == 1)
        {
            var b = data[0];
            if(b is >= 1 and <= 16)
            {
                var s = writer.GetSpan(1);
                s[0] = (byte) (0x50 + b);
                writer.Advance(1);
                return;
            }

            if(b == 0x81)
            {
                var s = writer.GetSpan(1);
                s[0] = 0x4f;
                writer.Advance(1);
                return;
            }
        }

        if(data.Length <= 0x4b)
        {
            var s = writer.GetSpan(1 + data.Length);
            s[0] = (byte) data.Length;
            data.CopyTo(s[1..]);
            writer.Advance(1 + data.Length);
        }
        else if(data.Length <= 0xff)
        {
            var s = writer.GetSpan(2 + data.Length);
            s[0] = 0x4c;
            s[1] = (byte) data.Length;
            data.CopyTo(s[2..]);
            writer.Advance(2 + data.Length);
        }
        else if(data.Length <= 0xffff)
        {
            var s = writer.GetSpan(3 + data.Length);
            s[0] = 0x4d;
            BinaryPrimitives.WriteUInt16LittleEndian(s[1..], (ushort) data.Length);
            data.CopyTo(s[3..]);
            writer.Advance(3 + data.Length);
        }
        else
        {
            var s = writer.GetSpan(5 + data.Length);
            s[0] = 0x4e;
            BinaryPrimitives.WriteUInt32LittleEndian(s[1..], (uint) data.Length);
            data.CopyTo(s[5..]);
            writer.Advance(5 + data.Length);
        }
    }

    public static BigInteger CompactBitsToTarget(uint compactBits)
    {
        var size = (int) (compactBits >> 24);
        var word = compactBits & 0x007fffffu;

        if((compactBits & 0x00800000u) != 0)
            return BigInteger.Zero;

        return size <= 3
            ? new BigInteger(word >> (8 * (3 - size)))
            : new BigInteger(word) << (8 * (size - 3));
    }

    public static byte[] TargetToLittleEndianBytes32(BigInteger target)
    {
        if(target.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(target));

        var raw = target.ToByteArray(isUnsigned: true, isBigEndian: false);
        if(raw.Length > 32)
            throw new ArgumentOutOfRangeException(nameof(target), "Target exceeds 256 bits");

        var result = new byte[32];
        raw.CopyTo(result, 0);
        return result;
    }

    public static byte[] HexTargetToLittleEndianBytes32(string targetHex)
    {
        var bytes = Convert.FromHexString(targetHex);
        if(bytes.Length != 32)
            throw new ArgumentException($"Expected 32-byte hex target, got {bytes.Length} bytes", nameof(targetHex));

        Array.Reverse(bytes);
        return bytes;
    }

    public static BigInteger ParseUnsignedBigEndianHex(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    public static double TargetToDifficulty(BigInteger target)
    {
        if(target.Sign <= 0)
            return 0d;

        return (double) new BigRational(BitcoinConstants.Diff1, target);
    }

    public static double LittleEndianBytes32ToDouble(ReadOnlySpan<byte> bytes32)
    {
        var w0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes32[0..8]);
        var w1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes32[8..16]);
        var w2 = BinaryPrimitives.ReadUInt64LittleEndian(bytes32[16..24]);
        var w3 = BinaryPrimitives.ReadUInt64LittleEndian(bytes32[24..32]);

        return w0
            + (w1 * 18446744073709551616.0)
            + (w2 * 340282366920938463463374607431768211456.0)
            + (w3 * 6277101735386680763835789423207666416102355444464034512896.0);
    }

    public static bool IsLessThanOrEqual256(ReadOnlySpan<byte> aLittleEndian, ReadOnlySpan<byte> bLittleEndian)
    {
        for(var offset = 24; offset >= 0; offset -= 8)
        {
            var aw = BinaryPrimitives.ReadUInt64LittleEndian(aLittleEndian.Slice(offset, 8));
            var bw = BinaryPrimitives.ReadUInt64LittleEndian(bLittleEndian.Slice(offset, 8));
            if(aw < bw)
                return true;
            if(aw > bw)
                return false;
        }

        return true;
    }

    public const long InitialBlockSubsidySats = 50L * BitcoinConstants.SatoshisPerBitcoin;
    public const ulong DefaultHalvingInterval = 210_000UL;

    public static long GetBlockSubsidySats(ulong blockHeight, ulong halvingInterval = DefaultHalvingInterval)
    {
        ArgumentOutOfRangeException.ThrowIfZero(halvingInterval);

        var halvings = blockHeight / halvingInterval;
        if(halvings >= 64)
            return 0L;

        return InitialBlockSubsidySats >> (int) halvings;
    }

    public static long BtcToSatoshis(decimal btc) =>
        decimal.ToInt64(decimal.Round(btc * BitcoinConstants.SatoshisPerBitcoin, 0, MidpointRounding.ToEven));

    public static decimal SatoshisToBtc(long satoshis) =>
        satoshis / (decimal) BitcoinConstants.SatoshisPerBitcoin;
}
