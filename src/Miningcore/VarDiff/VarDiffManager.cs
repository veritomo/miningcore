using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Extensions;

namespace Miningcore.VarDiff;

public static class VarDiffManager
{
    private const int BufferSize = 10;  // Last 10 shares should be enough
    private const double SafetyMargin = 1;    // ensure we don't miss a cycle due a sub-second fraction delta;

    public static double? Update(BitcoinWorkerContext context, VarDiffConfig options, TimeProvider clock)
    {
        var ctx = context.VarDiff;
        if(ctx == null)
            return null;

        var difficulty = context.Difficulty;
        var now = clock.GetUtcNow().UtcDateTime;
        var ts = now.ToUnixSeconds();

        lock(ctx.SyncRoot)
        {
            if(ctx.LastTs.HasValue)
            {
                var minDiff = options.MinDiff;
                var maxDiff = options.MaxDiff ?? Math.Max(minDiff, double.MaxValue); // for regtest
                var timeDelta = Math.Max(0d, ts - ctx.LastTs.Value);

                // make sure buffer exists as this point
                ctx.TimeBuffer ??= new DoubleRingBuffer(BufferSize);

                // Always calculate the time until now even there is no share submitted.
                var timeTotal = ctx.TimeBuffer.Sum() + timeDelta;
                var avg = timeTotal / (ctx.TimeBuffer.Size + 1);

                // Once there is a share submitted, store the time into the buffer and update the last time.
                ctx.TimeBuffer.PushBack(timeDelta);
                ctx.LastTs = ts;

                // Check if we need to change the difficulty
                var variance = options.TargetTime * (options.VariancePercent / 100.0);
                var tMin = options.TargetTime - variance;
                var tMax = options.TargetTime + variance;

                if(ts - ctx.LastRetarget < options.RetargetTime || (avg >= tMin && avg <= tMax))
                    return null;

                // Guard against division by zero on sub-millisecond share bursts
                var safeAvg = Math.Max(avg, 0.001);
                var newDiff = difficulty * options.TargetTime / safeAvg;

                if(TryApplyNewDiff(ref newDiff, difficulty, minDiff, maxDiff, ts, ctx, options, clock))
                    return newDiff;
            }
            else
            {
                // init
                ctx.LastRetarget = ts;
                ctx.LastTs = ts;
            }
        }

        return null;
    }

    public static double? IdleUpdate(BitcoinWorkerContext context, VarDiffConfig options, TimeProvider clock)
    {
        var ctx = context.VarDiff;
        if(ctx == null)
            return null;

        var difficulty = context.Difficulty;

        // abort if a regular update is just happening
        if(!ctx.SyncRoot.TryEnter())
            return null;

        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            var ts = now.ToUnixSeconds();
            double timeDelta;

            if(ctx.LastTs.HasValue)
                timeDelta = ts - ctx.LastTs.Value;
            else
                timeDelta = ts - ctx.Created.ToUnixSeconds();

            timeDelta += SafetyMargin;

            // we only get involved if there was never an update or the last update happened longer than retargetTime ago
            if(timeDelta < options.RetargetTime)
                return null;

            // update the last time
            ctx.LastTs = ts;

            var minDiff = options.MinDiff;
            var maxDiff = options.MaxDiff ?? Math.Max(minDiff, double.MaxValue); // for regtest

            // Always calculate the time until now even there is no share submitted.
            var timeTotal = (ctx.TimeBuffer?.Sum() ?? 0) + Math.Max(0d, timeDelta - SafetyMargin);
            var avg = timeTotal / ((ctx.TimeBuffer?.Size ?? 0) + 1);

            var safeAvg = Math.Max(avg, 0.001);
            var newDiff = difficulty * options.TargetTime / safeAvg;

            if(TryApplyNewDiff(ref newDiff, difficulty, minDiff, maxDiff, ts, ctx, options, clock))
                return newDiff;
        }

        finally
        {
            ctx.SyncRoot.Exit();
        }

        return null;
    }

    /// <summary>
    /// Assumes to be called with lock held
    /// </summary>
    private static bool TryApplyNewDiff(ref double newDiff, double oldDiff, double minDiff, double maxDiff, double ts,
        VarDiffContext ctx, VarDiffConfig options, TimeProvider clock)
    {
        // Max delta
        if(options.MaxDelta is > 0)
        {
            var delta = Math.Abs(newDiff - oldDiff);

            if(delta > options.MaxDelta)
            {
                if(newDiff > oldDiff)
                    newDiff -= delta - options.MaxDelta.Value;
                else if(newDiff < oldDiff)
                    newDiff += delta - options.MaxDelta.Value;
            }
        }

        // Clamp to valid range
        if(newDiff < minDiff)
            newDiff = minDiff;
        if(newDiff > maxDiff)
            newDiff = maxDiff;

        // RTC if the Diff is changed
        if(!(newDiff < oldDiff) && !(newDiff > oldDiff))
            return false;

        ctx.LastRetarget = ts;
        ctx.LastUpdate = clock.GetUtcNow().UtcDateTime;

        // Due to change of diff, Buffer needs to be cleared
        ctx.TimeBuffer?.Clear();

        return true;
    }
}
