using System.Buffers;
using System.Globalization;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Util;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinUtilsTests : TestBase
{
    [Theory]
    [InlineData("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", BitcoinNetwork.Main, "76a91462e907b15cbf27d5425399ebf6f0fb50ebb88f1888ac")]
    [InlineData("3J98t1WpEZ73CNmQviecrnyiWrnqRhWNLy", BitcoinNetwork.Main, "a914b472a266d0bd89c13706a4132ccfb16f7c3b9fcb87")]
    [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BitcoinNetwork.Main, "0014751e76e8199196d454941c45d1b3a323f1433bd6")]
    [InlineData("BC1QW508D6QEJXTDG4Y5R3ZARVARY0C5XW7KV8F3T4", BitcoinNetwork.Main, "0014751e76e8199196d454941c45d1b3a323f1433bd6")]
    [InlineData("bc1qrp33g0q5c5txsp9arysrx4k6zdkfs4nce4xj0gdcccefvpysxf3qccfmv3", BitcoinNetwork.Main, "00201863143c14c5166804bd19203356da136c985678cd4d27a1b8c6329604903262")]
    [InlineData("bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0", BitcoinNetwork.Main, "512079be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798")]
    [InlineData("tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", BitcoinNetwork.Test, "0014751e76e8199196d454941c45d1b3a323f1433bd6")]
    public void AddressToScriptPubKey_Decodes_Valid_Addresses(string address, BitcoinNetwork network, string expectedHex)
    {
        var scriptPubKey = BitcoinUtils.AddressToScriptPubKey(address, network);
        Assert.Equal(expectedHex, scriptPubKey.ToHexString());
    }

    [Theory]
    [InlineData("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNb", BitcoinNetwork.Main)] // bad Base58Check checksum
    [InlineData("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", BitcoinNetwork.Test)] // mainnet address on testnet
    [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t5", BitcoinNetwork.Main)] // bad Bech32 checksum
    [InlineData("Bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BitcoinNetwork.Main)] // mixed case Bech32
    [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BitcoinNetwork.Test)] // wrong HRP for network
    [InlineData("bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj1", BitcoinNetwork.Main)] // bad Bech32m checksum
    public void AddressToScriptPubKey_Rejects_Invalid_Addresses(string address, BitcoinNetwork network)
    {
        Assert.ThrowsAny<Exception>(() => BitcoinUtils.AddressToScriptPubKey(address, network));
    }

    [Theory]
    [InlineData("main", BitcoinNetwork.Main)]
    [InlineData("test", BitcoinNetwork.Test)]
    [InlineData("testnet4", BitcoinNetwork.Test)]
    [InlineData("regtest", BitcoinNetwork.RegTest)]
    [InlineData("signet", BitcoinNetwork.Signet)]
    public void ParseNetwork_Maps_Chain_Names(string chain, BitcoinNetwork expected)
    {
        Assert.Equal(expected, BitcoinUtils.ParseNetwork(chain));
    }

    [Fact]
    public void WriteVarInt_And_WriteScriptPushInt_Encode_Consensus_Bytes()
    {
        var writer = new ArrayBufferWriter<byte>();
        BitcoinUtils.WriteVarInt(writer, 0xfcu);
        BitcoinUtils.WriteVarInt(writer, 0xfdu);
        BitcoinUtils.WriteVarInt(writer, 0x1234u);
        BitcoinUtils.WriteVarInt(writer, 0x10000u);
        Assert.Equal("fcfdfd00fd3412fe00000100", Convert.ToHexStringLower(writer.WrittenSpan));

        writer.ResetWrittenCount();
        BitcoinUtils.WriteScriptPushInt(writer, 0);
        BitcoinUtils.WriteScriptPushInt(writer, 1);
        BitcoinUtils.WriteScriptPushInt(writer, 16);
        BitcoinUtils.WriteScriptPushInt(writer, 813750);
        BitcoinUtils.WriteScriptPushInt(writer, 0x80); // needs sign-extension byte
        Assert.Equal("00516003b66a0c028000", Convert.ToHexStringLower(writer.WrittenSpan));
    }

    [Fact]
    public void Target_And_256Bit_Comparison_Match_Expected_Values()
    {
        var diff1Target = BitcoinUtils.CompactBitsToTarget(0x1d00ffffu);
        Assert.Equal(BitcoinConstants.Diff1, diff1Target);
        Assert.Equal(1.0d, BitcoinUtils.TargetToDifficulty(diff1Target), 6);

        var targetHex = "0000ffff00000000000000000000000000000000000000000000000000000000";
        var targetLe = BitcoinUtils.HexTargetToLittleEndianBytes32(targetHex);
        var equalLe = (byte[]) targetLe.Clone();
        var smallerLe = (byte[]) targetLe.Clone();
        smallerLe[30] = 0x00;
        smallerLe[29] = 0xfe;
        var largerLe = (byte[]) targetLe.Clone();
        largerLe[30] = 0x01;

        Assert.True(BitcoinUtils.IsLessThanOrEqual256(targetLe, equalLe));
        Assert.True(BitcoinUtils.IsLessThanOrEqual256(smallerLe, targetLe));
        Assert.False(BitcoinUtils.IsLessThanOrEqual256(largerLe, targetLe));
    }

    [Fact]
    public void ValidateBlockTemplate_Enforces_Hex_And_Mandatory_BIP22_Rules()
    {
        var valid = new BlockTemplate
        {
            PreviousBlockhash = "00000000000000000001a1654108ee7c1afc003dec23b5a0400e4b86a1ad3609",
            Target = "0000ffff00000000000000000000000000000000000000000000000000000000",
            Bits = "1f00ffff",
            CurTime = 1665423220,
            Rules = ["csv", "!segwit", "taproot"]
        };
        BitcoinUtils.ValidateBlockTemplate(valid);

        var unsupportedMandatory = new BlockTemplate
        {
            PreviousBlockhash = valid.PreviousBlockhash,
            Target = valid.Target,
            Bits = valid.Bits,
            CurTime = valid.CurTime,
            Rules = ["!futurefork"]
        };
        Assert.Throws<InvalidOperationException>(() => BitcoinUtils.ValidateBlockTemplate(unsupportedMandatory));

        var badPrevHash = new BlockTemplate
        {
            PreviousBlockhash = "1234",
            Target = valid.Target,
            Bits = valid.Bits,
            CurTime = valid.CurTime
        };
        Assert.Throws<InvalidOperationException>(() => BitcoinUtils.ValidateBlockTemplate(badPrevHash));
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("0.00000001", 1L)]
    [InlineData("0.001", 100_000L)]
    [InlineData("3.125", 312_500_000L)]
    [InlineData("21000000", 2_100_000_000_000_000L)]
    public void Btc_Satoshi_Conversions_Are_Exact(string btcString, long expectedSatoshis)
    {
        var btc = decimal.Parse(btcString, CultureInfo.InvariantCulture);
        var satoshis = BitcoinUtils.BtcToSatoshis(btc);
        Assert.Equal(expectedSatoshis, satoshis);
        Assert.Equal(btc, BitcoinUtils.SatoshisToBtc(satoshis));
    }

    [Theory]
    [InlineData("ffffffffffffffffffffffffffffffffffffffffffffffffffffffffff000000")] // low difficulty
    [InlineData("00000000ffffffffffffffffffffffffffffffffffffffffffffffffffffffff")] // diff ~1
    [InlineData("00000000000000000003a4b5c6d7e8f90123456789abcdef0123456789abcdef")] // high mainnet difficulty
    public void LittleEndianBytes32ToDouble_MatchesBigRationalPrecision(string littleEndianHex)
    {
        var bytes = Convert.FromHexString(littleEndianHex);
        var actualDouble = BitcoinUtils.LittleEndianBytes32ToDouble(bytes);
        var actualDiff = BitcoinConstants.Diff1Double / actualDouble;

        var expectedDiff = (double) new BigRational(BitcoinConstants.Diff1, bytes.AsSpan().ToBigInteger());
        var relativeError = Math.Abs(actualDiff - expectedDiff) / expectedDiff;

        Assert.True(relativeError < 1e-12, $"Relative error {relativeError:E} exceeded 1e-12 (expected {expectedDiff}, actual {actualDiff})");
    }

    [Fact]
    public void HotPathCryptoAndDifficultyHelpers_AllocateZeroBytes()
    {
        Span<byte> header = stackalloc byte[80];
        header.Fill(0x42);
        Span<byte> digest = stackalloc byte[32];

        // Warm up JIT tiers
        Sha256D.Digest(header, digest);
        _ = BitcoinUtils.LittleEndianBytes32ToDouble(digest);
        _ = BitcoinUtils.LittleEndianBytes32ToDouble(stackalloc byte[32]);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for(var i = 0; i < 100; i++)
        {
            Sha256D.Digest(header, digest);
            _ = BitcoinUtils.LittleEndianBytes32ToDouble(digest);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
        Assert.Equal(0d, BitcoinUtils.LittleEndianBytes32ToDouble(stackalloc byte[32]));
    }

    [Theory]
    [InlineData("1A1zP1eP5QGefi2DMPTfTL5SLmv7DivfNa", BitcoinNetwork.Main, true)]
    [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t4", BitcoinNetwork.Main, true)]
    [InlineData("bc1p0xlxvlhemja6c4dqv22uapctqupfhlxm9h8z3k2e72q4k9hcz7vqzk5jj0", BitcoinNetwork.Main, true)]
    [InlineData("tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", BitcoinNetwork.Test, true)]
    [InlineData("bcrt1qw508d6qejxtdg4y5r3zarvary0c5xw7kygt080", BitcoinNetwork.RegTest, true)]
    [InlineData("invalid-address", BitcoinNetwork.Main, false)]
    [InlineData("bc1qw508d6qejxtdg4y5r3zarvary0c5xw7kv8f3t5", BitcoinNetwork.Main, false)]
    public void TryAddressToScriptPubKey_Validates_Addresses_Without_Throwing(string address, BitcoinNetwork network, bool expected)
    {
        var ok = BitcoinUtils.TryAddressToScriptPubKey(address, network, out var script);
        Assert.Equal(expected, ok);
        Assert.Equal(expected, script.Length > 0);
    }

    [Fact]
    public void GetBlockSubsidySats_Honors_Custom_Halving_Interval()
    {
        Assert.Equal(5_000_000_000L, BitcoinUtils.GetBlockSubsidySats(0, 150));
        Assert.Equal(2_500_000_000L, BitcoinUtils.GetBlockSubsidySats(150, 150));
        Assert.Equal(1_250_000_000L, BitcoinUtils.GetBlockSubsidySats(300, 150));
    }
}
