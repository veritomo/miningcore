using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Mining;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinExtraNonceProviderTests : TestBase
{
    [Fact]
    public void Next_Produces_Unique_Non_Overlapping_ExtraNonce1_Values()
    {
        var providerA = new BitcoinExtraNonceProvider("btc-1", clusterInstanceId: 1, NullLogger.Instance);
        var providerB = new BitcoinExtraNonceProvider("btc-1", clusterInstanceId: 2, NullLogger.Instance);

        var seenA = new HashSet<string>();
        var seenB = new HashSet<string>();

        for(var i = 0; i < 5000; i++)
        {
            var a = providerA.Next();
            var b = providerB.Next();

            Assert.Equal(8, a.Length);
            Assert.Equal(8, b.Length);
            Assert.StartsWith("1", a);
            Assert.StartsWith("2", b);
            Assert.True(seenA.Add(a));
            Assert.True(seenB.Add(b));
        }

        Assert.False(seenA.Overlaps(seenB));
    }

    [Fact]
    public void Constructor_Rejects_OutOfRange_ClusterInstanceId()
    {
        Assert.Throws<PoolStartupException>(() =>
            new BitcoinExtraNonceProvider("btc-1", clusterInstanceId: 16, NullLogger.Instance));
    }
}
