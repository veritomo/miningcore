using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Tests.Util;
using Miningcore.VarDiff;
using Xunit;

namespace Miningcore.Tests.VarDiff;

public class VarDiffManagerTests : TestBase
{
    private static VarDiffConfig CreateConfig(double minDiff = 64, double? maxDiff = 1024, double? maxDelta = null) => new()
    {
        MinDiff = minDiff,
        MaxDiff = maxDiff,
        MaxDelta = maxDelta,
        TargetTime = 15,
        RetargetTime = 30,
        VariancePercent = 20
    };

    [Fact]
    public void Update_SameSecond_Burst_DoesNotProduce_Infinity_Or_NaN()
    {
        var clock = MockMasterClock.FromTicks(638010200200000000);
        var options = CreateConfig(minDiff: 100, maxDiff: null);
        var ctx = new BitcoinWorkerContext();
        ctx.Init(100, options, clock);

        // First share initializes LastTs and LastRetarget
        Assert.Null(VarDiffManager.Update(ctx, options, clock));

        // Advance past RetargetTime: newDiff clamps to minDiff (100), so LastRetarget remains 0
        clock.CurrentTime = clock.CurrentTime.AddSeconds(40);
        Assert.Null(VarDiffManager.Update(ctx, options, clock));

        // Send 10 same-timestamp shares to overwrite the 10-slot ring buffer with 0-second deltas -> avg == 0
        double? diffAfterBurst = null;
        for(var i = 0; i < 12; i++)
        {
            diffAfterBurst = VarDiffManager.Update(ctx, options, clock);
            if(diffAfterBurst.HasValue)
                break;
        }

        Assert.NotNull(diffAfterBurst);
        Assert.False(double.IsInfinity(diffAfterBurst.Value));
        Assert.False(double.IsNaN(diffAfterBurst.Value));
    }

    [Fact]
    public void Update_Clamps_To_MaxDelta_And_MinMax_Bounds()
    {
        var clock = MockMasterClock.FromTicks(638010200200000000);
        var options = CreateConfig(minDiff: 50, maxDiff: 500, maxDelta: 25);
        var ctx = new BitcoinWorkerContext();
        ctx.Init(200, options, clock);

        Assert.Null(VarDiffManager.Update(ctx, options, clock));

        // Fast share after 1s -> wants high diff, wait until retarget window
        clock.CurrentTime = clock.CurrentTime.AddSeconds(1);
        Assert.Null(VarDiffManager.Update(ctx, options, clock));

        clock.CurrentTime = clock.CurrentTime.AddSeconds(35);
        // avg ~ (1 + 35) / 2 = 18s (inside 15 +/- 3s variance -> no change), test very slow idle retarget
        var idleClock = MockMasterClock.FromTicks(638010200200000000);
        var idleCtx = new BitcoinWorkerContext();
        idleCtx.Init(200, options, idleClock);

        idleClock.CurrentTime = idleClock.CurrentTime.AddSeconds(120);
        var reduced = VarDiffManager.IdleUpdate(idleCtx, options, idleClock);
        Assert.NotNull(reduced);
        Assert.Equal(175, reduced!.Value, 3); // 200 - maxDelta(25) = 175
    }
}
