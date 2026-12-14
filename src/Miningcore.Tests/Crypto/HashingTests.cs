using System;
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
        var hasher = new Sha256D();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("4f4eb6dbba8198745a278997e154e8309b571259e33fce4d3a31adea39dc9173", result);
    }

    [Fact]
    public void Sha256S_Hash()
    {
        var hasher = new Sha256S();
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("bd75a82b9957d6d043076dea52262635042693f1fe23bcadadaecc908e1e5cc6", result);
    }

    [Fact]
    public void DigestReverser_Hash()
    {
        var hasher = new DigestReverser(new Sha256S());
        var hash = new byte[32];
        hasher.Digest(testValue, hash);
        var result = hash.ToHexString();

        Assert.Equal("c65c1e8e90ccaeadadbc23fef193260435262652ea6d0743d0d657992ba875bd", result);
    }

    [Fact]
    public void DummyHasher_Should_Always_Throw()
    {
        var hasher = new Null();
        Assert.Throws<InvalidOperationException>(() => hasher.Digest(new byte[23], null));
        Assert.Throws<InvalidOperationException>(() => hasher.Digest(null, null));
    }
}
