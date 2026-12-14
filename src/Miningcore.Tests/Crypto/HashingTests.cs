using System.Linq;
using Miningcore.Crypto.Hashing.Algorithms;
using Miningcore.Extensions;
using Miningcore.Tests.Util;
using Xunit;

namespace Miningcore.Tests.Crypto;

public class HashingTests : TestBase
{
    private static readonly byte[] testValue = Enumerable.Repeat((byte) 0x80, 32).ToArray();

    [Fact]
    public void Sha256D_Hash()
    {
        var hash = new byte[32];
        Sha256D.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("4f4eb6dbba8198745a278997e154e8309b571259e33fce4d3a31adea39dc9173", result);
    }

    [Fact]
    public void Sha256D_Reversed_Hash()
    {
        var hash = new byte[32];
        Sha256D.DigestReversed(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("7391dc39eaad313a4dce3fe35912579b30e854e19789275a749881badbb64e4f", result);
    }
}
