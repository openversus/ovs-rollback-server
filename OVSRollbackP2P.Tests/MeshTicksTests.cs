using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

public class MeshTicksTests
{
    [Fact]
    public void Large_timestamps_do_not_overflow()
    {
        const long frequency = 1_000_000_000;
        Assert.Equal(9_000_000_000_000_000L, MeshTicks.ToMicros(9_000_000_000_000_000_000L, frequency));
        Assert.Equal(9_000_000_000_000_000_000L, MeshTicks.ToTicks(9_000_000_000_000_000L, frequency));
    }

    [Theory]
    [InlineData(1_000_000_000L)]
    [InlineData(10_000_000L)]
    [InlineData(3_579_545L)]
    public void Round_trip_is_within_one_tick(long frequency)
    {
        // Both conversions round down. Ticks to microseconds and back loses less than a microsecond's worth of ticks;
        // microseconds to ticks and back (every frequency here is above 1 MHz, so a tick is shorter than a
        // microsecond) gives the same microsecond or the one before.
        long ticksPerMicro = (frequency + 999_999) / 1_000_000;   // rounded up: 4 at 3,579,545
        foreach (long ticks in new[] { 1L, 999L, 123_456_789L, 86_400L * frequency, long.MaxValue / 2, long.MaxValue })
        {
            long back = MeshTicks.ToTicks(MeshTicks.ToMicros(ticks, frequency), frequency);
            Assert.InRange(ticks - back, 0, ticksPerMicro);
        }
        foreach (long micros in new[] { 1L, 999L, 123_456_789L, 9_000_000_000_000_000L })
        {
            long back = MeshTicks.ToMicros(MeshTicks.ToTicks(micros, frequency), frequency);
            Assert.InRange(micros - back, 0, 1);
        }
    }

    [Fact]
    public void Zero_is_zero()
    {
        Assert.Equal(0, MeshTicks.ToMicros(0, 1_000_000_000));
        Assert.Equal(0, MeshTicks.ToTicks(0, 1_000_000_000));
        Assert.Equal(0, MeshTicks.ToMicros(0, 3_579_545));
        Assert.Equal(0, MeshTicks.ToTicks(0, 3_579_545));
    }
}
