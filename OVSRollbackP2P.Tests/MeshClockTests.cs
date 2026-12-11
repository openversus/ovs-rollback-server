using OVS.Rollback.P2P;
using Xunit;

namespace OVS.Rollback.P2P.Tests;

public class MeshClockTests
{
    private const ushort Peer = 2;
    private const long Ms = 1000;

    /// <summary>One exchange taken at <paramref name="t4"/> with the given round trip and offset (peer minus mine).</summary>
    private static void Exchange(MeshClock clock, long t4, long rttMicros, long offsetMicros, long peerHoldMicros = 100)
    {
        long t1 = t4 - rttMicros - peerHoldMicros;
        long t2 = t1 + rttMicros / 2 + offsetMicros;
        long t3 = t2 + peerHoldMicros;
        clock.Sample(Peer, t1, t2, t3, t4);
    }

    [Fact]
    public void Offset_and_round_trip_from_one_exchange()
    {
        var clock = new MeshClock(0.1f);
        clock.Sample(Peer, 1000, 51500, 51700, 3200);

        Assert.True(clock.TryOffset(Peer, out var offset));
        Assert.Equal(49500, offset);

        Assert.True(clock.TryParityRttMs(Peer, 3200, median: true, 1_000_000, out var medianMs));
        Assert.Equal(2, medianMs);
        Assert.True(clock.TryParityRttMs(Peer, 3200, median: false, 1_000_000, out var averageMs));
        Assert.Equal(2, averageMs);
    }

    [Fact]
    public void The_lowest_round_trip_of_the_last_16_gives_the_offset()
    {
        var clock = new MeshClock(0.1f);
        long t = 10_000_000;
        for (int i = 0; i < 15; i++, t += 250 * Ms)
            Exchange(clock, t, 40 * Ms, offsetMicros: 9_000);
        Exchange(clock, t, 20 * Ms, offsetMicros: 5_000);
        t += 250 * Ms;

        Assert.True(clock.TryOffset(Peer, out var offset));
        Assert.Equal(5_000, offset);

        for (int i = 0; i < 16; i++, t += 250 * Ms)
            Exchange(clock, t, 40 * Ms, offsetMicros: 9_000);

        Assert.True(clock.TryOffset(Peer, out offset));
        Assert.Equal(9_000, offset);
    }

    [Fact]
    public void The_median_reads_only_the_window()
    {
        var clock = new MeshClock(0.1f);
        long t = 10_000_000;
        foreach (var rtt in new long[] { 20, 22, 90, 21 })
        {
            Exchange(clock, t, rtt * Ms, offsetMicros: 0);
            t += 250 * Ms;
        }
        long lastOfFour = t - 250 * Ms;

        Assert.True(clock.TryParityRttMs(Peer, lastOfFour, median: true, 1_000_000, out var ms));
        Assert.InRange(ms, 21, 22);

        long late = lastOfFour + 2_000 * Ms;
        Exchange(clock, late, 60 * Ms, offsetMicros: 0);
        Assert.True(clock.TryParityRttMs(Peer, late, median: true, 1_000_000, out ms));
        Assert.Equal(60, ms);
    }

    [Fact]
    public void The_median_of_an_empty_window_is_the_newest_sample()
    {
        var clock = new MeshClock(0.1f);
        Exchange(clock, 10_000_000, 30 * Ms, offsetMicros: 0);
        Exchange(clock, 10_250_000, 50 * Ms, offsetMicros: 0);

        Assert.True(clock.TryParityRttMs(Peer, 20_000_000, median: true, 1_000_000, out var ms));
        Assert.Equal(50, ms);
    }

    [Fact]
    public void The_average_follows_pingAlpha()
    {
        var clock = new MeshClock(0.5f);
        Exchange(clock, 10_000_000, 20 * Ms, offsetMicros: 0);
        Exchange(clock, 10_250_000, 40 * Ms, offsetMicros: 0);

        Assert.True(clock.TryParityRttMs(Peer, 10_250_000, median: false, 1_000_000, out var ms));
        Assert.Equal(30, ms);
    }

    [Fact]
    public void No_sample_no_answer()
    {
        var clock = new MeshClock(0.1f);
        Assert.False(clock.TryOffset(Peer, out _));
        Assert.False(clock.TryParityRttMs(Peer, 0, median: true, 1_000_000, out _));
        Assert.False(clock.TryParityRttMs(Peer, 0, median: false, 1_000_000, out _));

        Exchange(clock, 10_000_000, 20 * Ms, offsetMicros: 0);
        Assert.False(clock.TryOffset(3, out _));
        Assert.False(clock.TryParityRttMs(3, 10_000_000, median: true, 1_000_000, out _));
    }

    [Fact]
    public void A_round_trip_below_zero_is_read_as_zero()
    {
        var clock = new MeshClock(0.1f);
        // The peer claims to have held the request longer than the whole exchange took.
        clock.Sample(Peer, 1000, 5000, 9000, 2000);
        Assert.True(clock.TryParityRttMs(Peer, 2000, median: true, 1_000_000, out var ms));
        Assert.Equal(0, ms);
    }
}
