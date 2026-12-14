using Miningcore.VarDiff;
using Xunit;

namespace Miningcore.Tests.VarDiff;

public class DoubleRingBufferTests : TestBase
{
    [Fact]
    public void PushBack_Overwrites_Oldest_And_Maintains_Exact_Sum()
    {
        var buffer = new DoubleRingBuffer(3);
        Assert.Equal(0, buffer.Size);
        Assert.Equal(0d, buffer.Sum());

        buffer.PushBack(10);
        buffer.PushBack(20);
        Assert.Equal(2, buffer.Size);
        Assert.Equal(30d, buffer.Sum());

        buffer.PushBack(30);
        Assert.Equal(3, buffer.Size);
        Assert.Equal(60d, buffer.Sum());

        // Wraps around and overwrites 10 -> [40, 20, 30]
        buffer.PushBack(40);
        Assert.Equal(3, buffer.Size);
        Assert.Equal(90d, buffer.Sum());

        // Overwrites 20 -> [40, 50, 30]
        buffer.PushBack(50);
        Assert.Equal(3, buffer.Size);
        Assert.Equal(120d, buffer.Sum());

        buffer.Clear();
        Assert.Equal(0, buffer.Size);
        Assert.Equal(0d, buffer.Sum());

        buffer.PushBack(5);
        Assert.Equal(1, buffer.Size);
        Assert.Equal(5d, buffer.Sum());
    }
}
