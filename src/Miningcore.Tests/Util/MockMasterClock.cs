using System;

namespace Miningcore.Tests.Util;

public class MockMasterClock : TimeProvider
{
    public DateTime CurrentTime { get; set; }

    public override DateTimeOffset GetUtcNow() => new(CurrentTime, TimeSpan.Zero);

    public static MockMasterClock FromTicks(long value)
    {
        return new MockMasterClock
        {
            CurrentTime = new DateTime(value, DateTimeKind.Utc)
        };
    }
}
